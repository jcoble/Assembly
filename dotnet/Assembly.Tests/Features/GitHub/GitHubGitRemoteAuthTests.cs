using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Net.WebSockets;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.GitHub;
using Assembly.Infrastructure.Projects;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Draft.SourceControl;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Infrastructure.Remote;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Features.GitHub;

public sealed class GitHubGitRemoteAuthTests
{
    [Fact]
    public async Task GitOperations_never_retains_or_publishes_GitHubToken_and_allows_idempotent_retries()
    {
        const string tokenA = "gho_secret_token_alpha";
        const string tokenB = "gho_secret_token_beta";
        var time = new FakeTimeProvider();
        var topics = new TopicSet();
        await using var work = new BackgroundWork(time, TextWriter.Null);
        await using var operations = new GitOperations(work, topics, time, "remote-machine");

        var id = Guid.NewGuid();
        var publishedFrames = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new TaskCompletionSource<GitOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var watch = topics.Subscribe("gitOperation", operations.Key(id), _ => operations.Observe(id, "conn"), (_, json) =>
        {
            publishedFrames.Enqueue(json);
            var status = JsonSerializer.Deserialize(json, GitOperationsJson.Default.GitOperationStatus)!;
            if (status.State == "succeeded") terminal.TrySetResult(status);
        });

        var first = new GitOperationStart(operations.InstanceId, id, "sess-1", "fetch",
            JsonSerializer.SerializeToElement(new { }), GitHubToken: tokenA);
        var accepted = operations.Start(first, async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return JsonSerializer.SerializeToElement(new { message = "Fetched remotes" });
        });
        Assert.Equal("accepted", accepted.State);
        await entered.Task;

        // Idempotent retry with a different token or null token must NOT throw operation_id_conflict.
        var retryDifferent = operations.Start(first with { GitHubToken = tokenB }, _ => throw new InvalidOperationException("must not re-execute"));
        Assert.Equal("running", retryDifferent.State);
        var retryNull = operations.Start(first with { GitHubToken = null }, _ => throw new InvalidOperationException("must not re-execute"));
        Assert.Equal("running", retryNull.State);

        release.SetResult();
        var done = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("succeeded", done.State);

        // Status snapshot and every published topic frame must never leak either token.
        var statusJson = JsonSerializer.Serialize(operations.Status(id), GitOperationsJson.Default.GitOperationStatus);
        Assert.DoesNotContain(tokenA, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenB, statusJson, StringComparison.Ordinal);
        Assert.NotEmpty(publishedFrames);
        foreach (var frame in publishedFrames)
        {
            Assert.DoesNotContain(tokenA, frame, StringComparison.Ordinal);
            Assert.DoesNotContain(tokenB, frame, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Desktop_rejects_client_supplied_GitHubToken_and_Remote_enforces_action_and_format_allowlist()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        await using var remoteWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var localWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, TimeProvider.System, hosts.Remote.Fixture.Machine);
        await using var localOps = new GitOperations(localWork, hosts.Mac.Topics, TimeProvider.System, hosts.Mac.Fixture.Machine);

        using var localRepo = new GitHistoryTestRepository();
        await localRepo.InitializeAsync();
        await localRepo.Commit("Local initial");
        await localRepo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");

        using var remoteRepo = new GitHistoryTestRepository();
        await remoteRepo.InitializeAsync();
        await remoteRepo.Commit("Remote initial");
        await remoteRepo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");

        var remoteGit = new ScopeCapturingGit(remoteRepo.Git);
        var localGit = new ScopeCapturingGit(localRepo.Git);

        ICallRegistry? desktopCalls = null;
        hosts.Mac.AdditionalFeatures = calls => desktopCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var prReader = new PullRequestReader(remoteGit, UnavailableGitHubApi.Instance, new GitTextPatch(remoteGit));
            var prWriter = new PullRequestWriter(remoteGit, UnavailableGitHubApi.Instance, prReader);
            var writes = new CheckoutWrites();
            var routes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, remoteGit, acceptForwardedGitHubToken: true);
            routes.Register(calls);
            var roots = new ProjectRoots(new ProjectStore(hosts.Remote.Fixture.Db, TimeProvider.System));
            var sources = new SessionRowSources(hosts.Remote.Fixture.Db, hosts.Remote.Sessions, new MachineSet(new FakeMachine(null, hosts.Remote.Sessions)));
            var projectReads = new ProjectPullRequestReads(hosts.Remote.Fixture.Db, roots, sources, hosts.Remote.Fixture.Machine, prReader, null, null);
            new PullRequestsFeature(hosts.Remote.Sessions, prReader, routes, projectReads, remoteGit, writes, acceptForwardedGitHubToken: true).Register(calls);
            var sessionOps = new GitSessionOperations(hosts.Remote.Sessions, remoteGit, prWriter, writes, remoteOps, new(remoteGit, new UnavailableUtility()), prReader, hosts.Remote.Fixture.Db);
            new GitProjectOperations(remoteOps, new(new LocalProjectFolders(remoteGit), new GitWriter(remoteGit), writes, remoteOps),
                sessionOps, routes, new(projectReads, remoteOps, sessionOps, null), acceptForwardedGitHubToken: true).Register(calls);
        };

        await hosts.Start();
        await hosts.StartMirror();

        var localSession = hosts.Mac.Sessions.Create("claude", "", workingFolder: localRepo.Root);
        var remoteSession = hosts.Remote.Sessions.Create("claude", "", workingFolder: remoteRepo.Root);
        hosts.Mac.Sessions.Add(remoteSession.SessionId, "claude", "", "workbox-test", workingFolder: "/untrusted-copy");

        var desktopProvider = new FixedTokenProvider("gho_desktop_forwarded_token");
        var localWrites = new CheckoutWrites();
        var desktopReader = new PullRequestReader(localGit, UnavailableGitHubApi.Instance, new GitTextPatch(localGit));
        var desktopWriter = new PullRequestWriter(localGit, UnavailableGitHubApi.Instance, desktopReader);
        var desktopRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, localGit, gitHubTokens: desktopProvider);
        desktopRoutes.Register(desktopCalls!);
        var desktopRoots = new ProjectRoots(new ProjectStore(hosts.Mac.Fixture.Db, TimeProvider.System));
        var desktopSources = new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions, new MachineSet(new FakeMachine(null, hosts.Mac.Sessions)), hosts.Connections);
        var desktopProjectReads = new ProjectPullRequestReads(hosts.Mac.Fixture.Db, desktopRoots, desktopSources, hosts.Mac.Fixture.Machine, desktopReader, hosts.Mac.Forwarder, hosts.Connections);
        new PullRequestsFeature(hosts.Mac.Sessions, desktopReader, desktopRoutes, desktopProjectReads, localGit, localWrites).Register(desktopCalls!);
        var desktopSessionOps = new GitSessionOperations(hosts.Mac.Sessions, localGit, desktopWriter, localWrites, localOps, new(localGit, new UnavailableUtility()), desktopReader, hosts.Mac.Fixture.Db);
        new GitProjectOperations(localOps, new(new LocalProjectFolders(localGit), new GitWriter(localGit), localWrites, localOps),
            desktopSessionOps, desktopRoutes, new(desktopProjectReads, localOps, desktopSessionOps, hosts.Mac.Forwarder)).Register(desktopCalls!);

        var source = hosts.Mac.Fixture.Db.QueryFirst("SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

        // 1. Desktop (acceptForwardedGitHubToken = false) MUST refuse client-supplied GitHubToken on git/start & git/prepareCreatePr.
        using var desktopSocket = await ApiTests.OpenOwnerSocketAsync(hosts.Mac.Address, "isolated-token");

        var spoofLocalStart = await ApiTests.SocketRequestAsync(desktopSocket, 1, "git", "start",
            JsonSerializer.Serialize(new GitOperationStart(localOps.InstanceId, Guid.NewGuid(), localSession.SessionId, "fetch",
                JsonSerializer.SerializeToElement(new { }), GitHubToken: "gho_spoofed"), GitOperationsJson.Default.GitOperationStart));
        AssertForbidden(spoofLocalStart);

        var spoofRemoteStart = await ApiTests.SocketRequestAsync(desktopSocket, 2, "git", "start",
            JsonSerializer.Serialize(new GitOperationStart(remoteOps.InstanceId, Guid.NewGuid(), remoteSession.SessionId, "fetch",
                JsonSerializer.SerializeToElement(new { }), ExpectedSource: source, ExpectedCheckoutRoot: remoteRepo.Root, GitHubToken: "gho_spoofed"), GitOperationsJson.Default.GitOperationStart));
        AssertForbidden(spoofRemoteStart);

        var spoofPreparePr = await ApiTests.SocketRequestAsync(desktopSocket, 3, "git", "prepareCreatePr",
            JsonSerializer.Serialize(new PullRequestsFeature.PrepareCreatePrArgs(localSession.SessionId, "main", GitHubToken: "gho_spoofed"), PullRequestCallsJson.Default.PrepareCreatePrArgs));
        AssertForbidden(spoofPreparePr);

        // 2. Remote (acceptForwardedGitHubToken = true) MUST reject GitHubToken on disallowed actions and malformed tokens.
        using var remoteSocket = await ApiTests.OpenOwnerSocketAsync(hosts.Remote.Address, "isolated-token");

        foreach (var disallowedAction in new[] { "createPr", "review" })
        {
            var reply = await ApiTests.SocketRequestAsync(remoteSocket, 10, "git", "start",
                JsonSerializer.Serialize(new GitOperationStart(remoteOps.InstanceId, Guid.NewGuid(), remoteSession.SessionId, disallowedAction,
                    JsonSerializer.SerializeToElement(new { }), GitHubToken: "gho_valid_tok"), GitOperationsJson.Default.GitOperationStart));
            AssertForbidden(reply);
        }

        // prepareProjectFolder with kind="empty" or non-GitHub-HTTPS clone URL must reject GitHubToken with forbidden.
        var emptyFolder = await ApiTests.SocketRequestAsync(remoteSocket, 11, "git", "start",
            JsonSerializer.Serialize(new GitOperationStart(remoteOps.InstanceId, Guid.NewGuid(), null, "prepareProjectFolder",
                JsonSerializer.SerializeToElement(new ProjectFolderCreate("/tmp", "proj", "empty", null), ProjectsJson.Default.ProjectFolderCreate),
                GitHubToken: "gho_valid_tok"), GitOperationsJson.Default.GitOperationStart));
        AssertForbidden(emptyFolder);

        var nonGithubClone = await ApiTests.SocketRequestAsync(remoteSocket, 12, "git", "start",
            JsonSerializer.Serialize(new GitOperationStart(remoteOps.InstanceId, Guid.NewGuid(), null, "prepareProjectFolder",
                JsonSerializer.SerializeToElement(new ProjectFolderCreate("/tmp", "proj", "clone", "https://gitlab.com/owner/repo.git"), ProjectsJson.Default.ProjectFolderCreate),
                GitHubToken: "gho_valid_tok"), GitOperationsJson.Default.GitOperationStart));
        AssertForbidden(nonGithubClone);

        // Malformed tokens (empty, whitespace/newline, >65536 chars) rejected with bad_args on both start and prepareCreatePr.
        foreach (var badToken in new[] { "", "gho_bad\ntoken", "gho_bad token", new string('a', 65537) })
        {
            var badStart = await ApiTests.SocketRequestAsync(remoteSocket, 13, "git", "start",
                JsonSerializer.Serialize(new GitOperationStart(remoteOps.InstanceId, Guid.NewGuid(), remoteSession.SessionId, "fetch",
                    JsonSerializer.SerializeToElement(new { }), GitHubToken: badToken), GitOperationsJson.Default.GitOperationStart));
            Assert.Equal("error", badStart.GetProperty("t").GetString());
            Assert.Equal("bad_args", badStart.GetProperty("code").GetString());

            var badPrepare = await ApiTests.SocketRequestAsync(remoteSocket, 14, "git", "prepareCreatePr",
                JsonSerializer.Serialize(new PullRequestsFeature.PrepareCreatePrArgs(remoteSession.SessionId, "main", GitHubToken: badToken), PullRequestCallsJson.Default.PrepareCreatePrArgs));
            Assert.Equal("error", badPrepare.GetProperty("t").GetString());
            Assert.Equal("bad_args", badPrepare.GetProperty("code").GetString());
        }

        // 3. Legitimate Desktop -> Remote fetch forwards token inside GitHubGitAuthScope and clears scope afterward.
        var fetchId = Guid.NewGuid();
        var host = ApiTests.Result(await ApiTests.SocketRequestAsync(desktopSocket, 20, "git", "operation_host",
            JsonSerializer.Serialize(new GitOperationHostArgs(Session: remoteSession.SessionId, Action: "fetch", ExpectedSource: source), GitOperationsJson.Default.GitOperationHostArgs)));
        var remoteInstance = host.GetProperty("instanceId").GetString()!;

        await desktopSocket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "sub", id = 99, topic = "gitOperation", key = hosts.Remote.Fixture.Machine + "/" + fetchId.ToString("D") })),
            WebSocketMessageType.Text, true, default);
        await ApiTests.ReadFrameAsync(desktopSocket);

        var fetchStart = new GitOperationStart(remoteInstance, fetchId, remoteSession.SessionId, "fetch",
            JsonSerializer.SerializeToElement(new { }), ExpectedSource: source, ExpectedCheckoutRoot: remoteRepo.Root);
        await desktopSocket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "call", id = 21, feature = "git", method = "start", args = fetchStart },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
            WebSocketMessageType.Text, true, default);

        var done = await ReadUntilTerminalAsync(desktopSocket);
        Assert.Equal("succeeded", done.GetProperty("state").GetString());
        Assert.Contains(("fetch", "gho_desktop_forwarded_token"), remoteGit.ObservedScopes);
        Assert.Null(GitHubGitAuthScope.Current);
    }

    [Fact]
    public async Task Remote_createPr_and_remote_clone_forward_desktop_GitHub_token_only_when_applicable()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        await using var remoteWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var localWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, TimeProvider.System, hosts.Remote.Fixture.Machine);
        await using var localOps = new GitOperations(localWork, hosts.Mac.Topics, TimeProvider.System, hosts.Mac.Fixture.Machine);
        await using var ghFixture = new GitHubFixture();
        ghFixture.Enqueue("/user", """{"login":"jesse"}""");
        await ghFixture.SignInAsync("gho_forwarded_pr_clone_token", "jesse");

        var remoteParent = Path.Combine(Path.GetTempPath(), "assembly-remote-clone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(remoteParent);
        using var remoteRepo = new GitHistoryTestRepository();
        await remoteRepo.InitializeAsync();
        await remoteRepo.Commit("Initial");
        await remoteRepo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");

        var remoteGit = new ScopeCapturingGit(remoteRepo.Git);
        ICallRegistry? desktopCalls = null;
        hosts.Mac.AdditionalFeatures = calls => desktopCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var prReader = new PullRequestReader(remoteGit, UnavailableGitHubApi.Instance, new GitTextPatch(remoteGit));
            var prWriter = new PullRequestWriter(remoteGit, UnavailableGitHubApi.Instance, prReader);
            var writes = new CheckoutWrites();
            var routes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, remoteGit, acceptForwardedGitHubToken: true);
            routes.Register(calls);
            var folders = new LocalProjectFolders(remoteGit);
            new FoldersFeature(folders).Register(calls);
            var roots = new ProjectRoots(new ProjectStore(hosts.Remote.Fixture.Db, TimeProvider.System));
            var sources = new SessionRowSources(hosts.Remote.Fixture.Db, hosts.Remote.Sessions, new MachineSet(new FakeMachine(null, hosts.Remote.Sessions)));
            var projectReads = new ProjectPullRequestReads(hosts.Remote.Fixture.Db, roots, sources, hosts.Remote.Fixture.Machine, prReader, null, null);
            new PullRequestsFeature(hosts.Remote.Sessions, prReader, routes, projectReads, remoteGit, writes, acceptForwardedGitHubToken: true).Register(calls);
            var sessionOps = new GitSessionOperations(hosts.Remote.Sessions, remoteGit, prWriter, writes, remoteOps, new(remoteGit, new UnavailableUtility()), prReader, hosts.Remote.Fixture.Db);
            new GitProjectOperations(remoteOps, new(folders, new GitWriter(remoteGit), writes, remoteOps),
                sessionOps, routes, new(projectReads, remoteOps, sessionOps, null), acceptForwardedGitHubToken: true).Register(calls);
        };

        try
        {
            await hosts.Start();
            await hosts.StartMirror();

            var remoteSession = hosts.Remote.Sessions.Create("claude", "", workingFolder: remoteRepo.Root);
            hosts.Mac.Sessions.Add(remoteSession.SessionId, "claude", "", "workbox-test", workingFolder: "/untrusted-copy");

            var tokenProvider = new GitHubSettingsGitTokenProvider(ghFixture.Settings);
            var localGit = new GitCli(tokenProvider: tokenProvider);
            var localWrites = new CheckoutWrites();
            var localFolders = new LocalProjectFolders(localGit);
            var projectStore = new ProjectStore(hosts.Mac.Fixture.Db, TimeProvider.System);
            var coordinator = new NewProjectCoordinator(projectStore, hosts.Mac.Fixture.Db, localFolders, new GitWriter(localGit), localWrites, localOps, hosts.Connections, tokenProvider);
            var desktopReader = new PullRequestReader(localGit, ghFixture.Http, new GitTextPatch(localGit));
            var desktopWriter = new PullRequestWriter(localGit, ghFixture.Http, desktopReader);
            var desktopRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, localGit, gitHubTokens: tokenProvider);
            desktopRoutes.Register(desktopCalls!);
            var desktopRoots = new ProjectRoots(projectStore);
            var desktopSources = new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions, new MachineSet(new FakeMachine(null, hosts.Mac.Sessions)), hosts.Connections);
            var desktopProjectReads = new ProjectPullRequestReads(hosts.Mac.Fixture.Db, desktopRoots, desktopSources, hosts.Mac.Fixture.Machine, desktopReader, hosts.Mac.Forwarder, hosts.Connections);
            new PullRequestsFeature(hosts.Mac.Sessions, desktopReader, desktopRoutes, desktopProjectReads, localGit, localWrites).Register(desktopCalls!);
            var desktopSessionOps = new GitSessionOperations(hosts.Mac.Sessions, localGit, desktopWriter, localWrites, localOps, new(localGit, new UnavailableUtility()), desktopReader, hosts.Mac.Fixture.Db);
            new GitProjectOperations(localOps, new(localFolders, new GitWriter(localGit), localWrites, localOps),
                desktopSessionOps, desktopRoutes, new(desktopProjectReads, localOps, desktopSessionOps, hosts.Mac.Forwarder), coordinator).Register(desktopCalls!);

            var source = hosts.Mac.Fixture.Db.QueryFirst("SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
                row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

            using var socket = await ApiTests.OpenOwnerSocketAsync(hosts.Mac.Address, "isolated-token");

            // 1. Remote createPr forwards Desktop's GitHub OAuth token to remote prepareCreatePr push.
            ghFixture.Enqueue("/repos/owner/repo/pulls", """{"number":88,"html_url":"https://github.com/owner/repo/pull/88"}""");
            var prOpId = Guid.NewGuid();
            var prStart = new GitOperationStart(localOps.InstanceId, prOpId, remoteSession.SessionId, "createPr",
                JsonSerializer.SerializeToElement(new { @base = "main", title = "Forwarded PR", description = "Desc", draft = false }),
                ExpectedSource: source, ExpectedCheckoutRoot: remoteRepo.Root);

            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "sub", id = 101, topic = "gitOperation", key = localOps.Key(prOpId) })),
                WebSocketMessageType.Text, true, default);
            await ApiTests.ReadFrameAsync(socket);
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "call", id = 102, feature = "git", method = "start", args = prStart },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
                WebSocketMessageType.Text, true, default);

            var prDone = await ReadUntilTerminalAsync(socket);
            Assert.Equal("succeeded", prDone.GetProperty("state").GetString());
            Assert.Contains(("push", "gho_forwarded_pr_clone_token"), remoteGit.ObservedScopes);

            // 2. Remote clone via createProject -> prepareProjectFolder forwards token for https://github.com/ only.
            var cloneOpId = Guid.NewGuid();
            var cloneStart = new GitOperationStart(localOps.InstanceId, cloneOpId, null, "createProject",
                JsonSerializer.SerializeToElement(new NewProjectCreate("workbox-test", remoteParent, "gh-clone", "clone", "https://github.com/owner/private-repo.git"), ProjectsJson.Default.NewProjectCreate));
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "sub", id = 103, topic = "gitOperation", key = localOps.Key(cloneOpId) })),
                WebSocketMessageType.Text, true, default);
            await ApiTests.ReadFrameAsync(socket);
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "call", id = 104, feature = "git", method = "start", args = cloneStart },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
                WebSocketMessageType.Text, true, default);

            var cloneDone = await ReadUntilTerminalAsync(socket);
            Assert.Equal("succeeded", cloneDone.GetProperty("state").GetString());
            Assert.Contains(("clone", "gho_forwarded_pr_clone_token"), remoteGit.ObservedScopes);

            // 3. Remote clone of non-GitHub host receives NO forwarded token (scope is null).
            var nonGhOpId = Guid.NewGuid();
            var nonGhStart = new GitOperationStart(localOps.InstanceId, nonGhOpId, null, "createProject",
                JsonSerializer.SerializeToElement(new NewProjectCreate("workbox-test", remoteParent, "gl-clone", "clone", "https://gitlab.com/owner/other.git"), ProjectsJson.Default.NewProjectCreate));
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "sub", id = 105, topic = "gitOperation", key = localOps.Key(nonGhOpId) })),
                WebSocketMessageType.Text, true, default);
            await ApiTests.ReadFrameAsync(socket);
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "call", id = 106, feature = "git", method = "start", args = nonGhStart },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
                WebSocketMessageType.Text, true, default);

            var nonGhDone = await ReadUntilTerminalAsync(socket);
            Assert.Equal("succeeded", nonGhDone.GetProperty("state").GetString());
            Assert.Contains(("clone", (string?)null), remoteGit.ObservedScopes);
        }
        finally
        {
            if (Directory.Exists(remoteParent)) Directory.Delete(remoteParent, recursive: true);
        }
    }

    private static void AssertForbidden(JsonElement reply)
    {
        Assert.Equal("error", reply.GetProperty("t").GetString());
        Assert.Equal("failed", reply.GetProperty("code").GetString());
        Assert.Equal("forbidden", reply.GetProperty("message").GetString());
    }

    private static async Task<JsonElement> ReadUntilTerminalAsync(ClientWebSocket socket)
    {
        JsonElement? terminal = null;
        var gotResult = false;
        while (!gotResult || terminal is null)
        {
            var frame = await ApiTests.ReadFrameAsync(socket);
            var kind = frame.GetProperty("t").GetString();
            if (kind == "result") { gotResult = true; continue; }
            if (kind == "error") Assert.Fail("Unexpected socket error: " + frame.GetRawText());
            var item = kind == "state" ? frame.GetProperty("items")[0].GetProperty("item") : frame.GetProperty("item");
            if (item.GetProperty("state").GetString() is "succeeded" or "failed" or "uncertain" or "cancelled")
                terminal = item;
        }
        return terminal.Value;
    }

    private sealed class FixedTokenProvider(string? token) : IGitHubGitTokenProvider
    {
        public Task<string?> TryGetTokenAsync(CancellationToken ct) => Task.FromResult(token);
    }

    private sealed class ScopeCapturingGit(IGit inner) : IGit
    {
        public ConcurrentQueue<(string Command, string? Token)> ObservedScopes { get; } = new();

        public async Task<GitRun> RunAsync(string folder, IReadOnlyList<string> arguments, string? stdin, TimeSpan? limit, CancellationToken cancellationToken)
        {
            if (arguments.Count > 0 && arguments[0] is "fetch" or "pull" or "push")
            {
                ObservedScopes.Enqueue((arguments[0], GitHubGitAuthScope.Current));
                return new GitRun(0, "", "");
            }
            if (arguments.Count >= 4 && arguments[0] == "clone")
            {
                ObservedScopes.Enqueue(("clone", GitHubGitAuthScope.Current));
                // Initialize a real git repo at destination so ProjectFolderCreation's final inspection succeeds.
                var destination = arguments[3];
                return await inner.RunAsync(destination, ["init", "-b", "main"], null, limit, cancellationToken);
            }
            return await inner.RunAsync(folder, arguments, stdin, limit, cancellationToken);
        }

        public IAsyncEnumerable<string> ReadAsync(string folder, IReadOnlyList<string> arguments, IReadOnlyList<string>? input, CancellationToken cancellationToken) =>
            inner.ReadAsync(folder, arguments, input, cancellationToken);
    }

    private sealed class UnavailableUtility : Assembly.Application.Common.Agents.IUtilityModel
    {
        public Task<Assembly.Application.Common.Agents.UtilityResult> CompleteAsync(string prompt, CancellationToken ct) =>
            Task.FromResult(new Assembly.Application.Common.Agents.UtilityResult(Assembly.Application.Common.Agents.UtilityStatus.Unavailable, null, null));
    }
}

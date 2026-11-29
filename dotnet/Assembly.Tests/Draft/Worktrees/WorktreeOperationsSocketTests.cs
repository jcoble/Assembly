using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Socket;
using Assembly.Tests.Engine;
using Assembly.Tests.Infrastructure.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Draft.Worktrees;

public sealed class WorktreeOperationsSocketTests : IDisposable
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _temp = Directory.CreateTempSubdirectory("worktree-ops-").FullName;
    private readonly GitCli _git = new();

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
    }

    [Fact]
    public async Task Remove_refuses_main_and_dirty_without_force_unlocks_on_force_and_prunes_only_target_row()
    {
        var repo = Path.Combine(_temp, "repo");
        await InitRepoAsync(repo);
        var clean = Path.Combine(_temp, "wt-clean");
        var lockedDirty = Path.Combine(_temp, "wt-locked-dirty");
        var prunableOne = Path.Combine(_temp, "wt-prunable-1");
        var prunableTwo = Path.Combine(_temp, "wt-prunable-2");
        await GitAsync(repo, "worktree", "add", "-b", "clean", clean);
        await GitAsync(repo, "worktree", "add", "-b", "locked-dirty", lockedDirty);
        await GitAsync(repo, "worktree", "lock", lockedDirty);
        await File.WriteAllTextAsync(Path.Combine(lockedDirty, "wip.txt"), "unsaved");
        await GitAsync(repo, "worktree", "add", "-b", "gone-1", prunableOne);
        await GitAsync(prunableOne, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "Unpushed commit on gone-1");
        await GitAsync(repo, "worktree", "add", "-b", "gone-2", prunableTwo);
        Directory.Delete(prunableOne, true);
        Directory.Delete(prunableTwo, true);

        await using var host = new TwoHosts.Host(windowCalls: true);
        await using var work = new BackgroundWork(host.Fixture.Time, TextWriter.Null);
        var ops = new GitOperations(work, host.Topics, host.Fixture.Time, host.Fixture.Machine);
        var routes = new SourceControlFeature(host.Sessions, host.Fixture.Db, ops, null, null, _git);
        host.AdditionalFeatures = calls =>
            new WorktreesFeature(host.Sessions, _git, new CheckoutWrites(), routes, time: host.Fixture.Time).Register(calls);
        await host.Start();
        var session = host.Sessions.Create("custom-cli", repo, workingFolder: repo).SessionId;
        using var socket = await Open(host.Address);

        // Main worktree is always refused.
        var mainRefused = await Call(socket, "remove", JsonSerializer.Serialize(new { session, path = repo, force = true }, Camel));
        Assert.Equal("failed", mainRefused.GetProperty("code").GetString());
        Assert.Contains("primary checkout", mainRefused.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        // Locked dirty worktree is refused without force and stays intact.
        var lockedRefused = await Call(socket, "remove", JsonSerializer.Serialize(new { session, path = lockedDirty, force = false }, Camel));
        Assert.Equal("failed", lockedRefused.GetProperty("code").GetString());
        Assert.True(Directory.Exists(lockedDirty));

        // Clean worktree removes cleanly without force.
        var cleanRemoved = Result(await Call(socket, "remove", JsonSerializer.Serialize(new { session, path = clean, force = false }, Camel)));
        Assert.False(string.IsNullOrWhiteSpace(cleanRemoved.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(clean));

        // Locked dirty worktree unlocks and removes with force = true.
        var forcedRemoved = Result(await Call(socket, "remove", JsonSerializer.Serialize(new { session, path = lockedDirty, force = true }, Camel)));
        Assert.False(string.IsNullOrWhiteSpace(forcedRemoved.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(lockedDirty));

        // Removing prunableOne clears ONLY prunableOne (even with unpushed commits, keeping the branch intact), leaving prunableTwo intact!
        var prunedOne = Result(await Call(socket, "remove", JsonSerializer.Serialize(new { session, path = prunableOne, force = false }, Camel)));
        Assert.False(string.IsNullOrWhiteSpace(prunedOne.GetProperty("message").GetString()));
        var remaining = Result(await Call(socket, "list", JsonSerializer.Serialize(new { session }, Camel)))
            .GetProperty("worktrees").EnumerateArray().Select(w => w.GetProperty("path").GetString()!).ToArray();
        Assert.Contains(repo, remaining);
        Assert.DoesNotContain(prunableOne, remaining);
        Assert.Contains(prunableTwo, remaining);
        var branchKept = await _git.RunAsync(repo, ["rev-parse", "--verify", "refs/heads/gone-1"], null, null, CancellationToken.None);
        Assert.Equal(0, branchKept.ExitCode);
    }

    [Fact]
    public async Task Archive_writes_complete_snapshot_including_patches_untracked_and_bundle_and_refuses_main()
    {
        var repo = Path.Combine(_temp, "archive-repo");
        await InitRepoAsync(repo);
        var linked = Path.Combine(_temp, "wt-archive");
        await GitAsync(repo, "worktree", "add", "-b", "feature/archive-test", linked);
        await File.WriteAllTextAsync(Path.Combine(linked, "tracked.txt"), "initial\n");
        await GitAsync(linked, "add", "tracked.txt");
        await GitAsync(linked, "-c", "commit.gpgsign=false", "commit", "-m", "Add tracked file");
        await File.WriteAllTextAsync(Path.Combine(linked, "tracked.txt"), "staged\n");
        await GitAsync(linked, "add", "tracked.txt");
        await File.WriteAllTextAsync(Path.Combine(linked, "tracked.txt"), "unstaged\n");
        Directory.CreateDirectory(Path.Combine(linked, "nested"));
        await File.WriteAllTextAsync(Path.Combine(linked, "nested", "notes.txt"), "keep me");

        await using var host = new TwoHosts.Host(windowCalls: true);
        await using var work = new BackgroundWork(host.Fixture.Time, TextWriter.Null);
        var ops = new GitOperations(work, host.Topics, host.Fixture.Time, host.Fixture.Machine);
        var routes = new SourceControlFeature(host.Sessions, host.Fixture.Db, ops, null, null, _git);
        host.AdditionalFeatures = calls =>
            new WorktreesFeature(host.Sessions, _git, new CheckoutWrites(), routes, time: host.Fixture.Time).Register(calls);
        await host.Start();
        var session = host.Sessions.Create("custom-cli", repo, workingFolder: repo).SessionId;
        using var socket = await Open(host.Address);

        var mainRefused = await Call(socket, "archive", JsonSerializer.Serialize(new { session, path = repo }, Camel));
        Assert.Equal("failed", mainRefused.GetProperty("code").GetString());
        Assert.Contains("primary checkout", mainRefused.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var archived = Result(await Call(socket, "archive", JsonSerializer.Serialize(new { session, path = linked })));
        var archiveDir = archived.GetProperty("archivePath").GetString()!;
        Assert.True(Directory.Exists(archiveDir));
        Assert.True(File.Exists(Path.Combine(archiveDir, "status.txt")));
        Assert.True(File.Exists(Path.Combine(archiveDir, "commits.txt")));
        Assert.Contains("Add tracked file", await File.ReadAllTextAsync(Path.Combine(archiveDir, "commits.txt")));
        Assert.Contains("staged", await File.ReadAllTextAsync(Path.Combine(archiveDir, "staged.patch")));
        Assert.Contains("unstaged", await File.ReadAllTextAsync(Path.Combine(archiveDir, "unstaged.patch")));
        Assert.Contains("nested/notes.txt", await File.ReadAllTextAsync(Path.Combine(archiveDir, "untracked.txt")));
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(archiveDir, "untracked", "nested", "notes.txt")));
        Assert.True(File.Exists(Path.Combine(archiveDir, "head.bundle")));
    }

    [Fact]
    public async Task InspectHelper_propagates_cancellation_and_StartAgentSession_anchors_to_worktree_using_configured_provider()
    {
        var repo = Path.Combine(_temp, "agent-repo");
        await InitRepoAsync(repo);
        var linked = Path.Combine(_temp, "wt-agent");
        await GitAsync(repo, "worktree", "add", "-b", "feature/agent", linked);

        var utility = new FakeUtility();
        var launcher = new FakeCatalogLauncher([new("provider-alpha", "Alpha", "/usr/bin/alpha", [], null)]);
        var checkouts = Directory.CreateDirectory(Path.Combine(_temp, "checkouts")).FullName;
        var topics = new TopicSet();
        using var fixture = new EngineFixture(topics: topics);
        var projects = new ProjectStore(fixture.Db, fixture.Time);
        var projectRoots = new ProjectRoots(projects);
        var sessions = SessionStore.Open(fixture.Db, fixture.Time, checkouts);
        var cutover = new SessionCutover(fixture.Db, sessions, launcher, checkouts, fixture.Time,
            projectRoots: projectRoots, projectUse: projectRoots);
        await using var runtime = EngineRuntime.Start(fixture.Db, topics, fixture.Time, fixture.Limits, cutover: cutover);
        var project = fixture.Db.Writer.Write("test.add", s => projects.AddOrRestore(s, "local", repo, "Repo", null).Project);
        await using var work = new BackgroundWork(fixture.Time, TextWriter.Null);
        var ops = new GitOperations(work, topics, fixture.Time, fixture.Machine);
        var routes = new SourceControlFeature(sessions, fixture.Db, ops, null, null, _git, projects: projectRoots);
        var starter = new WorktreeAgentStarter(runtime, launcher, projectRoots, fixture.Time,
            projectOfSession: id => sessions.Get(id)?.ProjectId);
        var calls = new SocketDispatcher(fixture.Db.Writer, topics, fixture.Time, NullLogger.Instance);
        new WorktreesFeature(sessions, _git, new CheckoutWrites(), routes, utility, starter, fixture.Time).Register(calls);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint("isolated-token", calls, fixture.Machine, fixture.Time, engineMachine: runtime.Machine);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        var session = fixture.Db.Writer.Write("test.create",
            scope => sessions.Create(scope, "provider-alpha", Guid.NewGuid().ToString("N"), repo, project.Id, null, title: "Root")).SessionId;
        using var socket = await Open(address);

        // Inspect succeeds with utility result.
        utility.Next = (_, _) => Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, "Safe to remove once reviewed.", null));
        var inspected = Result(await Call(socket, "inspectHelper", JsonSerializer.Serialize(new { session, facts = $"Branch: feature/agent\nPath: {linked}" }, Camel)));
        Assert.Equal("Safe to remove once reviewed.", inspected.GetProperty("answer").GetString());

        // Cancelling inspectHelper propagates CancellationToken to IUtilityModel.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        utility.Next = async (_, ct) =>
        {
            using var reg = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            try
            {
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
            }
            finally
            {
                if (ct.IsCancellationRequested) cancelled.TrySetResult();
            }
            return new UtilityResult(UtilityStatus.Failed, null, "cancelled");
        };
        await Send(socket, JsonSerializer.Serialize(new
        {
            t = "call",
            id = 55,
            feature = "worktrees",
            method = "inspectHelper",
            args = new { session, facts = $"Branch: feature/agent\nPath: {linked}" }
        }, Camel));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Send(socket, """{"t":"cancel","id":55}""");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancelFrame = await Read(socket);
        Assert.Equal("error", cancelFrame.GetProperty("t").GetString());
        Assert.Equal("cancelled", cancelFrame.GetProperty("code").GetString());

        // StartAgentSession creates an Engine session anchored to linked worktree cwd, inheriting projectId from session when omitted.
        var started = Result(await Call(socket, "startAgentSession", JsonSerializer.Serialize(new
        {
            session,
            cwd = linked,
            title = "Review worktree",
            prompt = "Inspect remaining diff and advise."
        }, Camel)));
        var newSessionId = started.GetProperty("sessionId").GetString()!;
        Assert.Equal("provider-alpha", started.GetProperty("agent").GetString());
        Assert.False(string.IsNullOrWhiteSpace(started.GetProperty("messageId").GetString()));
        Assert.Equal(linked, fixture.Text("SELECT folder FROM engine_session WHERE id=$id", new SqlArg("$id", newSessionId)));
        Assert.Equal(project.Id, fixture.Text("SELECT project_id FROM engine_session WHERE id=$id", new SqlArg("$id", newSessionId)));
        Assert.Equal("Inspect remaining diff and advise.",
            fixture.Text("SELECT text FROM engine_message WHERE to_session_id=$id", new SqlArg("$id", newSessionId)));

        // Fails cleanly when no provider is configured.
        launcher.Clear();
        var noProvider = await Call(socket, "startAgentSession", JsonSerializer.Serialize(new
        {
            session,
            cwd = linked,
            title = "Blocked",
            prompt = "No provider available."
        }, Camel));
        Assert.Equal("configuration_unavailable", noProvider.GetProperty("code").GetString());
        await app.StopAsync();
    }

    [Fact]
    public async Task Remote_worktree_operations_route_to_owner_and_enforce_expected_source()
    {
        var localRepo = Path.Combine(_temp, "local-repo");
        var remoteRepo = Path.Combine(_temp, "remote-repo");
        await InitRepoAsync(localRepo);
        await InitRepoAsync(remoteRepo);
        var localWt = Path.Combine(_temp, "local-wt");
        var remoteWt = Path.Combine(_temp, "remote-wt");
        await GitAsync(localRepo, "worktree", "add", "-b", "local-branch", localWt);
        await GitAsync(remoteRepo, "worktree", "add", "-b", "remote-branch", remoteWt);

        await using var hosts = new TwoHosts(windowCalls: true, forwardCommands: true);
        await using var localWork = new BackgroundWork(hosts.Mac.Fixture.Time, TextWriter.Null);
        await using var remoteWork = new BackgroundWork(hosts.Remote.Fixture.Time, TextWriter.Null);
        var localOps = new GitOperations(localWork, hosts.Mac.Topics, hosts.Mac.Fixture.Time, hosts.Mac.Fixture.Machine);
        var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, hosts.Remote.Fixture.Time, hosts.Remote.Fixture.Machine);

        ICallRegistry? macCalls = null;
        hosts.Mac.AdditionalFeatures = calls => macCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var remoteRoutes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, _git);
            new WorktreesFeature(hosts.Remote.Sessions, _git, new CheckoutWrites(), remoteRoutes, time: hosts.Remote.Fixture.Time).Register(calls);
        };
        await hosts.Start();
        await hosts.StartMirror();

        var localRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, _git);
        new WorktreesFeature(hosts.Mac.Sessions, _git, new CheckoutWrites(), localRoutes, time: hosts.Mac.Fixture.Time).Register(macCalls!);

        var owned = hosts.Remote.Sessions.Create("custom-cli", remoteRepo, workingFolder: remoteRepo);
        hosts.Mac.Sessions.Add(owned.SessionId, "custom-cli", remoteRepo, "workbox-test", workingFolder: localRepo);
        var origin = hosts.Mac.Fixture.Db.QueryFirst(
            "SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

        using var client = await Open(hosts.Mac.Address);

        // Missing or stale expectedSource is refused before touching either repo.
        Assert.Equal("source_changed", (await Call(client, "list", JsonSerializer.Serialize(new { session = owned.SessionId }, Camel))).GetProperty("code").GetString());
        Assert.Equal("source_changed", (await Call(client, "remove", JsonSerializer.Serialize(new
        {
            session = owned.SessionId,
            path = remoteWt,
            force = false,
            expectedSource = new ExpectedSource(origin.Machine, origin.Generation + 5, origin.RouteMachine)
        }, Camel))).GetProperty("code").GetString());
        Assert.True(Directory.Exists(remoteWt));
        Assert.True(Directory.Exists(localWt));

        // Valid expectedSource reads and removes ONLY from remoteRepo, leaving localRepo untouched.
        var listed = Result(await Call(client, "list", JsonSerializer.Serialize(new { session = owned.SessionId, expectedSource = origin }, Camel)));
        var paths = listed.GetProperty("worktrees").EnumerateArray().Select(w => w.GetProperty("path").GetString()!).ToArray();
        Assert.Contains(remoteWt, paths);
        Assert.DoesNotContain(localWt, paths);

        var removed = Result(await Call(client, "remove", JsonSerializer.Serialize(new
        {
            session = owned.SessionId,
            path = remoteWt,
            force = false,
            expectedSource = origin
        }, Camel)));
        Assert.False(string.IsNullOrWhiteSpace(removed.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(remoteWt));
        Assert.True(Directory.Exists(localWt));

        // Disconnecting mirror refuses subsequent remote worktree calls.
        await hosts.DisconnectMirror();
        var disconnected = await Call(client, "list", JsonSerializer.Serialize(new { session = owned.SessionId, expectedSource = origin }, Camel));
        Assert.Equal("source_changed", disconnected.GetProperty("code").GetString());
    }

    private async Task InitRepoAsync(string root)
    {
        Directory.CreateDirectory(root);
        var origin = root + "-origin.git";
        await GitAsync(_temp, "init", "--bare", origin);
        await GitAsync(root, "init", "-b", "main");
        await GitAsync(root, "config", "user.name", "Worktree Test");
        await GitAsync(root, "config", "user.email", "worktree@example.invalid");
        await GitAsync(root, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "Initial commit");
        await GitAsync(root, "remote", "add", "origin", origin);
        await GitAsync(root, "push", "-u", "origin", "main");
    }

    private async Task GitAsync(string folder, params string[] args)
    {
        var run = await _git.RunAsync(folder, args, null, null, CancellationToken.None);
        Assert.True(run.ExitCode == 0, $"git {string.Join(' ', args)} failed: {run.Error}");
    }

    private sealed class FakeUtility : IUtilityModel
    {
        public Func<string, CancellationToken, Task<UtilityResult>> Next { get; set; } =
            (_, _) => Task.FromResult(new UtilityResult(UtilityStatus.Unavailable, null, "unavailable"));
        public Task<UtilityResult> CompleteAsync(string prompt, CancellationToken cancellationToken) => Next(prompt, cancellationToken);
    }

    private sealed class FakeCatalogLauncher(List<AgentDescriptor> agents) : IAgentLauncher
    {
        public IReadOnlyList<AgentDescriptor> Agents => agents;
        public bool CanRunTerminalAuthentication => false;
        public void Clear() => agents.Clear();
        public void ValidateFolder(string folder)
        {
            if (!Directory.Exists(folder)) throw new CallFailed("Folder does not exist.");
        }
        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
            StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
            IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static async Task<ClientWebSocket> Open(Uri httpAddress)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{httpAddress.Authority}/socket"), default);
        await Send(socket, """{"t":"hello","protocol":1,"token":"isolated-token"}""");
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static async Task<JsonElement> Call(WebSocket socket, string method, string argsJson)
    {
        await Send(socket, $$"""{"t":"call","id":1,"feature":"worktrees","method":"{{method}}","args":{{argsJson}}}""");
        return await Read(socket);
    }

    private static JsonElement Result(JsonElement frame)
    {
        Assert.True(frame.GetProperty("t").GetString() == "result", $"Expected result frame, got: {frame}");
        return frame.GetProperty("result");
    }

    private static Task Send(WebSocket socket, string frame) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> Read(WebSocket socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            bytes.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(bytes.ToArray());
        return json.RootElement.Clone();
    }
}

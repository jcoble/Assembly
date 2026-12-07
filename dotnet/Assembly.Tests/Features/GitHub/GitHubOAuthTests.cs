using System.Net;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Application.Features.GitHub;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.GitHub;
using Assembly.Infrastructure.Projects;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Infrastructure.Remote;

using Assembly.Tests.Support;

namespace Assembly.Tests.Features.GitHub;

public sealed class GitHubOAuthTests
{
    [Fact]
    public async Task Verifier_memory_is_zeroed_when_attempt_is_replaced_claimed_or_disposed()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture(time: clock);
        f.Enqueue("/login/device/code", """{"device_code":"dev-1","user_code":"ABCD-1111","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.Enqueue("/login/device/code", """{"device_code":"dev-2","user_code":"ABCD-2222","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        await f.OAuth.BeginAsync(default);
        var firstVerifier = f.OAuth.ActiveVerifier!;
        Assert.Contains(firstVerifier, b => b != 0);

        await f.OAuth.BeginAsync(default);
        var secondVerifier = f.OAuth.ActiveVerifier!;
        Assert.All(firstVerifier, b => Assert.Equal((byte)0, b));
        Assert.Contains(secondVerifier, b => b != 0);

        await f.OAuth.DisposeAsync();
        Assert.All(secondVerifier, b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public async Task Stale_mismatched_or_cancelled_oauth_claim_is_rejected_without_storing_token()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture(time: clock);
        f.Enqueue("/login/device/code", """{"device_code":"dev-1","user_code":"ABCD-1111","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.Enqueue("/login/device/code", """{"device_code":"dev-2","user_code":"ABCD-2222","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        var first = await f.OAuth.BeginAsync(default);
        var second = await f.OAuth.BeginAsync(default);
        var secondCode = f.OAuth.ActiveVerifier!;

        // Cancelling a replaced or unknown operation leaves the active attempt untouched.
        await f.OAuth.CancelAsync(first.OperationId);
        await f.OAuth.CancelAsync("wrong-op");
        Assert.NotNull(f.OAuth.ActiveVerifier);
        Assert.Equal(second.OperationId, f.Settings.Read().PendingAttemptId);

        // Cancelling the active operation stops polling, clears pending state, and zeroes device code.
        await f.OAuth.CancelAsync(second.OperationId);
        Assert.Null(f.OAuth.ActiveVerifier);
        Assert.All(secondCode, b => Assert.Equal((byte)0, b));
        Assert.Null(f.Settings.Read().PendingAttemptId);
        Assert.False(f.Settings.Read().HasToken);
        Assert.Empty(f.Secrets.Items);
    }

    [Theory]
    [InlineData("http://github.com/login/device")]
    [InlineData("https://evil.example/login/device")]
    [InlineData("https://github.com/other/path")]
    [InlineData("https://user:pass@github.com/login/device")]
    [InlineData("javascript:alert(1)")]
    public async Task Non_github_or_non_https_authorization_urls_are_refused(string badUrl)
    {
        await using var f = new GitHubFixture();
        f.Enqueue("/login/device/code", JsonSerializer.Serialize(new { device_code = "dev-1", user_code = "ABCD-1111", verification_uri = badUrl }));
        var error = await Assert.ThrowsAsync<GitHubException>(() => f.OAuth.BeginAsync(default));
        Assert.Equal("invalid_authorization_url", error.Code);
        Assert.Null(f.OAuth.ActiveVerifier);
    }

    [Fact]
    public async Task Rpc_lifecycle_begin_claim_cancel_signOut_publishes_settings_and_enforces_owner_only()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture("http://127.0.0.1:8787", clock);
        List<GitHubSettingsView> published = [];
        var connectedSignal = new TaskCompletionSource<GitHubSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = f.Topics.Subscribe("github-settings", null, _ => { }, (_, json) =>
        {
            var view = JsonSerializer.Deserialize(json, GitHubJson.Default.GitHubSettingsView)!;
            published.Add(view);
            if (view.State == "connected") connectedSignal.TrySetResult(view);
        });
        try
        {
            f.Enqueue("/login/device/code", """{"device_code":"dev-live","user_code":"WXYZ-9876","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
            f.Enqueue("/login/oauth/access_token", """{"error":"authorization_pending"}""");
            f.Enqueue("/login/oauth/access_token", """{"access_token":"gho_live_secret_token"}""");
            f.Enqueue("/user", """{"login":"jesse"}""");

            // oauthBegin returns immediately without long-polling inside the 30 s RPC window.
            var started = await f.RequestAsync("oauthBegin", new { });
            var opId = started.GetProperty("operationId").GetString()!;
            Assert.Equal("WXYZ-9876", started.GetProperty("userCode").GetString());
            Assert.Equal("https://github.com/login/device", started.GetProperty("authorizationUrl").GetString());
            Assert.Equal(5, started.GetProperty("intervalSeconds").GetInt32());
            Assert.StartsWith("http://127.0.0.1:8787/login/device/code", f.Handler.Requests[0].FullUri);
            Assert.Equal(opId, f.Settings.Read().PendingAttemptId);
            var deviceCodeBytes = f.OAuth.ActiveVerifier!;

            // First poll returns authorization_pending; second poll returns access_token -> background poller commits & publishes.
            await clock.WaitForTimerCountAsync(2); // Attempt lifetime CTS + first 5 s poll timer
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.WaitForTimerCountAsync(3); // Second 5 s poll timer after authorization_pending
            clock.Advance(TimeSpan.FromSeconds(5));

            var connected = await connectedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("jesse", connected.Login);
            Assert.True(connected.HasToken);
            Assert.Equal("connected", connected.State);
            Assert.Null(connected.PendingAttemptId);
            Assert.Null(connected.Error);
            Assert.Equal("gho_live_secret_token", await f.ActiveSecretText());
            Assert.Contains(published, v => v.State == "connected" && v.Login == "jesse");
            Assert.Null(f.OAuth.ActiveVerifier);
            Assert.All(deviceCodeBytes, b => Assert.Equal((byte)0, b));

            // Stored token is immediately readable by GitHubSettingsGitTokenProvider.
            var gitTokenProvider = new GitHubSettingsGitTokenProvider(f.Settings);
            Assert.Equal("gho_live_secret_token", await gitTokenProvider.TryGetTokenAsync(default));

            var cleared = await f.RequestAsync("signOut", new { });
            Assert.False(cleared.GetProperty("hasToken").GetBoolean());
            await f.Settings.ReconcileAsync(default);
            Assert.Equal("unconfigured", f.Settings.Read().State);
            Assert.Empty(f.Secrets.Items);
            Assert.Null(await gitTokenProvider.TryGetTokenAsync(default));

            // Unknown fields and phone peer access are rejected.
            await Assert.ThrowsAsync<JsonException>(() => f.RequestAsync("settings", new { extra = 1 }));
            f.Peer = new PhonePeer("phone");
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => f.RequestAsync("settings", new { }))).Reason);
        }
        finally { f.Topics.Unsubscribe(sub); }
    }

    [Fact]
    public async Task DeviceFlow_slow_down_increases_poll_interval_by_five_seconds_before_completing()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture("http://127.0.0.1:8787", clock);
        f.Enqueue("/login/device/code", """{"device_code":"dev-slow","user_code":"SLOW-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.Enqueue("/login/oauth/access_token", """{"error":"slow_down"}""", status: 400);
        f.Enqueue("/login/oauth/access_token", """{"access_token":"gho_after_slow_down"}""");
        f.Enqueue("/user", """{"login":"octocat"}""");

        await f.OAuth.BeginAsync(default);
        await clock.WaitForTimerCountAsync(2); // lifetime (900s) + first poll (5s)

        clock.Advance(TimeSpan.FromSeconds(5));
        await clock.WaitForTimerCountAsync(3); // second poll timer after slow_down
        Assert.Equal(TimeSpan.FromSeconds(10), clock.CreatedDelays[^1]);

        // Advancing only 5 s must not fire the backed-off 10 s timer yet.
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, f.Handler.RequestCount);

        // Advancing the remaining 5 s completes the token exchange.
        clock.Advance(TimeSpan.FromSeconds(5));
        await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("connected", f.Settings.Read().State);
        Assert.Equal("octocat", f.Settings.Read().Login);
        Assert.Equal("gho_after_slow_down", await f.ActiveSecretText());
    }

    [Fact]
    public async Task DeviceFlow_expired_token_and_lifetime_timeout_publish_oauth_expired_and_zero_device_code()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture("http://127.0.0.1:8787", clock);
        List<GitHubSettingsView> published = [];
        var sub = f.Topics.Subscribe("github-settings", null, _ => { }, (_, json) =>
            published.Add(JsonSerializer.Deserialize(json, GitHubJson.Default.GitHubSettingsView)!));
        try
        {
            // 1. Server returns expired_token.
            f.Enqueue("/login/device/code", """{"device_code":"dev-exp-1","user_code":"EXPD-1111","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
            f.Enqueue("/login/oauth/access_token", """{"error":"expired_token"}""");

            await f.OAuth.BeginAsync(default);
            var firstBytes = f.OAuth.ActiveVerifier!;
            await clock.WaitForTimerCountAsync(2);
            clock.Advance(TimeSpan.FromSeconds(5));
            await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(f.OAuth.ActiveVerifier);
            Assert.All(firstBytes, b => Assert.Equal((byte)0, b));
            Assert.Equal("oauth_expired", f.Settings.Read().Error);
            Assert.Null(f.Settings.Read().PendingAttemptId);
            Assert.Contains(published, v => v.Error == "oauth_expired" && v.PendingAttemptId is null);

            // 2. Local attempt lifetime (expires_in) elapses before GitHub approves.
            published.Clear();
            f.Enqueue("/login/device/code", """{"device_code":"dev-exp-2","user_code":"EXPD-2222","verification_uri":"https://github.com/login/device","expires_in":30,"interval":60}""");
            await f.OAuth.BeginAsync(default);
            var secondBytes = f.OAuth.ActiveVerifier!;
            await clock.WaitForTimerCountAsync(4); // prior 2 + new lifetime (30s) + new poll (60s)
            clock.Advance(TimeSpan.FromSeconds(30));
            await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(f.OAuth.ActiveVerifier);
            Assert.All(secondBytes, b => Assert.Equal((byte)0, b));
            Assert.Equal("oauth_expired", f.Settings.Read().Error);
            Assert.Null(f.Settings.Read().PendingAttemptId);
            Assert.False(f.Settings.Read().HasToken);
        }
        finally { f.Topics.Unsubscribe(sub); }
    }

    [Fact]
    public async Task DeviceFlow_access_denied_and_network_error_publish_error_and_zero_device_code()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture("http://127.0.0.1:8787", clock);

        // 1. User denies access on GitHub.
        f.Enqueue("/login/device/code", """{"device_code":"dev-deny","user_code":"DENY-1111","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.Enqueue("/login/oauth/access_token", """{"error":"access_denied"}""");
        await f.OAuth.BeginAsync(default);
        var denyBytes = f.OAuth.ActiveVerifier!;
        await clock.WaitForTimerCountAsync(2);
        clock.Advance(TimeSpan.FromSeconds(5));
        await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(f.OAuth.ActiveVerifier);
        Assert.All(denyBytes, b => Assert.Equal((byte)0, b));
        Assert.Equal("oauth_denied", f.Settings.Read().Error);
        Assert.Null(f.Settings.Read().PendingAttemptId);

        // 2. Transport error during background poll.
        f.Enqueue("/login/device/code", """{"device_code":"dev-net","user_code":"NETW-2222","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.EnqueueHandler("/login/oauth/access_token", (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")));
        await f.OAuth.BeginAsync(default);
        var netBytes = f.OAuth.ActiveVerifier!;
        await clock.WaitForTimerCountAsync(4);
        clock.Advance(TimeSpan.FromSeconds(5));
        await f.OAuth.ActivePollTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(f.OAuth.ActiveVerifier);
        Assert.All(netBytes, b => Assert.Equal((byte)0, b));
        Assert.Equal("oauth_transport", f.Settings.Read().Error);
        Assert.Null(f.Settings.Read().PendingAttemptId);
        Assert.False(f.Settings.Read().HasToken);
    }

    [Fact]
    public async Task DeviceFlow_cancel_mid_poll_and_sign_out_stop_background_poller_without_storing_token()
    {
        var clock = new GitHubFixture.PollingClock();
        await using var f = new GitHubFixture("http://127.0.0.1:8787", clock);
        var inFlightPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Enqueue("/login/device/code", """{"device_code":"dev-mid","user_code":"MIDP-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.EnqueueHandler("/login/oauth/access_token", async (_, ct) =>
        {
            inFlightPoll.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"gho_never"}""", Encoding.UTF8, "application/json") };
        });

        var started = await f.RequestAsync("oauthBegin", new { });
        var opId = started.GetProperty("operationId").GetString()!;
        var deviceBytes = f.OAuth.ActiveVerifier!;
        await clock.WaitForTimerCountAsync(2);
        clock.Advance(TimeSpan.FromSeconds(5));
        await inFlightPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await f.RequestAsync("oauthCancel", new { operationId = opId });
        Assert.True(f.OAuth.ActivePollTask.IsCompleted);
        Assert.Null(f.OAuth.ActiveVerifier);
        Assert.All(deviceBytes, b => Assert.Equal((byte)0, b));
        Assert.Null(f.Settings.Read().PendingAttemptId);
        Assert.Null(f.Settings.Read().Error);
        Assert.False(f.Settings.Read().HasToken);
        Assert.Empty(f.Secrets.Items);

        // signOut while a Device Flow poll is running must also stop the poller and zero its device code.
        var inFlightPoll2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Enqueue("/login/device/code", """{"device_code":"dev-signout","user_code":"SOU7-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        f.EnqueueHandler("/login/oauth/access_token", async (_, ct) =>
        {
            inFlightPoll2.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"gho_never2"}""", Encoding.UTF8, "application/json") };
        });

        await f.RequestAsync("oauthBegin", new { });
        var secondDeviceBytes = f.OAuth.ActiveVerifier!;
        await clock.WaitForTimerCountAsync(4);
        clock.Advance(TimeSpan.FromSeconds(5));
        await inFlightPoll2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await f.RequestAsync("signOut", new { });
        Assert.True(f.OAuth.ActivePollTask.IsCompleted);
        Assert.Null(f.OAuth.ActiveVerifier);
        Assert.All(secondDeviceBytes, b => Assert.Equal((byte)0, b));
        Assert.Null(f.Settings.Read().PendingAttemptId);
        Assert.False(f.Settings.Read().HasToken);
    }

    [Fact]
    public async Task PullRequest_reader_and_writer_use_github_http_client_headers_and_surface_not_signed_in()
    {
        await using var f = new GitHubFixture();
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        await repo.Commit("Initial");
        await repo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");

        var reader = new PullRequestReader(repo.Git, f.Http, new GitTextPatch(repo.Git));
        var writer = new PullRequestWriter(repo.Git, f.Http, reader);

        // Signed-out read surfaces structured github_not_signed_in code.
        var notSignedIn = await Assert.ThrowsAsync<CallFailed>(() => reader.ListAsync(["owner/repo"], "open", null, null, default));
        Assert.Equal(GitHubApiErrors.NotSignedIn, notSignedIn.Reason);

        // Sign in and run GraphQL search + REST PR create round-trips with required GitHub headers.
        f.Enqueue("/user", """{"login":"octocat"}""");
        await f.SignInAsync("gho_valid_token", "octocat");
        f.Handler.Requests.Clear();

        f.Enqueue("/graphql", """{"data":{"search":{"issueCount":1,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[{"number":12,"title":"OAuth PR","url":"https://github.com/owner/repo/pull/12","isDraft":false,"updatedAt":"2026-11-29T10:00:00Z","state":"OPEN","headRefName":"feat","baseRefName":"main","repository":{"nameWithOwner":"owner/repo"},"author":{"login":"octocat"}}]}}}""");
        var page = await reader.ListAsync(["owner/repo"], "open", null, null, default);
        Assert.Equal(12, Assert.Single(page.Items).Number);
        Assert.Equal("Bearer gho_valid_token", f.Handler.Requests[0].Headers["Authorization"]);
        Assert.Equal("2022-11-28", f.Handler.Requests[0].Headers["X-GitHub-Api-Version"]);
        Assert.Contains("application/vnd.github+json", f.Handler.Requests[0].Headers["Accept"]);
        Assert.Contains("Assembly", f.Handler.Requests[0].Headers["User-Agent"]);

        f.Enqueue("/repos/owner/repo/pulls", """{"number":15,"html_url":"https://github.com/owner/repo/pull/15"}""");
        var created = await writer.CreateOnGitHubAsync("owner/repo", "feat", "main", "New OAuth PR", "Body text", true, default);
        Assert.Equal(15, created.Number);
        Assert.Equal("https://github.com/owner/repo/pull/15", created.Url);

        // HTTP 401 marks connection unauthorized and surfaces github_not_signed_in.
        f.Enqueue("/graphql", """{"message":"Bad credentials"}""", status: 401);
        var revoked = await Assert.ThrowsAsync<CallFailed>(() => reader.ListAsync(["owner/repo"], "open", null, null, default));
        Assert.Equal(GitHubApiErrors.NotSignedIn, revoked.Reason);
        Assert.Equal("unauthorized", f.Settings.Read().State);
    }

    [Fact]
    public async Task Remote_session_createPr_pushes_on_remote_and_creates_pr_on_desktop_without_remote_github()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        await using var remoteWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var localWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, TimeProvider.System, hosts.Remote.Fixture.Machine);
        await using var localOps = new GitOperations(localWork, hosts.Mac.Topics, TimeProvider.System, hosts.Mac.Fixture.Machine);
        await using var ghFixture = new GitHubFixture();
        ghFixture.Enqueue("/user", """{"login":"jesse"}""");
        await ghFixture.SignInAsync("gho_desktop_token", "jesse");

        using var remoteRepo = new GitHistoryTestRepository();
        await remoteRepo.InitializeAsync();
        await remoteRepo.Commit("Initial");
        await remoteRepo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");
        var remotePushGit = new RecordingPushGit(remoteRepo.Git);

        ICallRegistry? desktopCalls = null;
        hosts.Mac.AdditionalFeatures = calls => desktopCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var prReader = new PullRequestReader(remotePushGit, UnavailableGitHubApi.Instance, new GitTextPatch(remotePushGit));
            var prWriter = new PullRequestWriter(remotePushGit, UnavailableGitHubApi.Instance, prReader);
            var writes = new CheckoutWrites();
            var routes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, remotePushGit);
            routes.Register(calls);
            var roots = new ProjectRoots(new ProjectStore(hosts.Remote.Fixture.Db, TimeProvider.System));
            var sources = new SessionRowSources(hosts.Remote.Fixture.Db, hosts.Remote.Sessions, new MachineSet(new FakeMachine(null, hosts.Remote.Sessions)));
            var projectReads = new ProjectPullRequestReads(hosts.Remote.Fixture.Db, roots, sources, hosts.Remote.Fixture.Machine, prReader, null, null);
            new PullRequestsFeature(hosts.Remote.Sessions, prReader, routes, projectReads, remotePushGit, writes).Register(calls);
            var sessionOps = new GitSessionOperations(hosts.Remote.Sessions, remotePushGit, prWriter, writes, remoteOps, new(remotePushGit, new UnavailableUtility()), prReader, hosts.Remote.Fixture.Db);
            new GitProjectOperations(remoteOps, new(new LocalProjectFolders(remotePushGit), new GitWriter(remotePushGit), writes, remoteOps),
                sessionOps, routes, new(projectReads, remoteOps, sessionOps, null)).Register(calls);
        };

        await hosts.Start();
        await hosts.StartMirror();

        var remoteSession = hosts.Remote.Sessions.Create("claude", "", workingFolder: remoteRepo.Root);
        hosts.Mac.Sessions.Add(remoteSession.SessionId, "claude", "", "workbox-test", workingFolder: "/untrusted-desktop-copy");

        var localGit = new GitCli();
        var localWrites = new CheckoutWrites();
        var desktopReader = new PullRequestReader(localGit, ghFixture.Http, new GitTextPatch(localGit));
        var desktopWriter = new PullRequestWriter(localGit, ghFixture.Http, desktopReader);
        var desktopRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, localGit);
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

        using var socket = await ApiTests.OpenOwnerSocketAsync(hosts.Mac.Address, "isolated-token");
        var host = ApiTests.Result(await ApiTests.SocketRequestAsync(socket, 1, "git", "operation_host",
            JsonSerializer.Serialize(new GitOperationHostArgs(Session: remoteSession.SessionId, Action: "createPr", ExpectedSource: source), GitOperationsJson.Default.GitOperationHostArgs)));
        Assert.Equal(hosts.Mac.Fixture.Machine, host.GetProperty("machine").GetString());

        ghFixture.Enqueue("/repos/owner/repo/pulls", """{"number":77,"html_url":"https://github.com/owner/repo/pull/77"}""");
        var opId = Guid.NewGuid();
        var startArgs = new GitOperationStart(host.GetProperty("instanceId").GetString()!, opId, remoteSession.SessionId, "createPr",
            JsonSerializer.SerializeToElement(new { @base = "main", title = "Remote OAuth PR", description = "Pushed from remote", draft = false }),
            ExpectedSource: source, ExpectedCheckoutRoot: remoteRepo.Root);

        // Subscribe before starting, then read frames until the start result and terminal status arrive.
        await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "sub", id = 99, topic = "gitOperation", key = localOps.Key(opId) })),
            System.Net.WebSockets.WebSocketMessageType.Text, true, default);
        await ApiTests.ReadFrameAsync(socket);
        await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "call", id = 2, feature = "git", method = "start", args = startArgs },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
            System.Net.WebSockets.WebSocketMessageType.Text, true, default);

        JsonElement? terminal = null;
        var gotResult = false;
        while (!gotResult || terminal is null)
        {
            var frame = await ApiTests.ReadFrameAsync(socket);
            var frameType = frame.GetProperty("t").GetString();
            if (frameType == "result")
            {
                gotResult = true;
                continue;
            }
            if (frameType == "error") Assert.Fail("Unexpected socket error: " + frame.GetRawText());
            var item = frameType == "state"
                ? frame.GetProperty("items")[0].GetProperty("item")
                : frame.GetProperty("item");
            if (item.GetProperty("state").GetString() is "succeeded" or "failed" or "uncertain" or "cancelled")
                terminal = item;
        }

        Assert.Equal("succeeded", terminal.Value.GetProperty("state").GetString());
        Assert.Equal(77, terminal.Value.GetProperty("result").GetProperty("number").GetInt32());
        Assert.Equal(1, remotePushGit.Pushes);
    }

    private sealed class RecordingPushGit(Assembly.Application.Common.Git.IGit inner) : Assembly.Application.Common.Git.IGit
    {
        public int Pushes;
        public Task<Assembly.Application.Common.Git.GitRun> RunAsync(string root, IReadOnlyList<string> args, string? input, TimeSpan? limit, CancellationToken ct)
        {
            if (args.Count > 0 && args[0] == "push")
            {
                Pushes++;
                return Task.FromResult(new Assembly.Application.Common.Git.GitRun(0, "", ""));
            }
            return inner.RunAsync(root, args, input, limit, ct);
        }
        public IAsyncEnumerable<string> ReadAsync(string root, IReadOnlyList<string> args, IReadOnlyList<string>? input, CancellationToken ct) =>
            inner.ReadAsync(root, args, input, ct);
    }

    private sealed class UnavailableUtility : Assembly.Application.Common.Agents.IUtilityModel
    {
        public Task<Assembly.Application.Common.Agents.UtilityResult> CompleteAsync(string prompt, CancellationToken ct) =>
            Task.FromResult(new Assembly.Application.Common.Agents.UtilityResult(Assembly.Application.Common.Agents.UtilityStatus.Unavailable, null, null));
    }
}

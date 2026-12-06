using System.Text.Json;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;
using Assembly.Remote.Serve;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Infrastructure.Remote;

namespace Assembly.Tests.Integration;

/// <summary>
/// Kind 3 end-to-end flow: Desktop host &lt;-&gt; in-process <see cref="ServeRun"/> remote host covering
/// remote project/session creation, live turn &amp; row mirroring, forwarded files/git/terminal operations,
/// reconnect recovery, and offline cache fallback after remote disconnect.
/// </summary>
public sealed class RemoteRelayMirrorFlowTests
{
    private const string Token = "integration-remote-token";
    private const string Route = "workbox-test";

    [Fact]
    public async Task Desktop_and_remote_ServeRun_sync_sessions_forward_files_git_terminal_and_serve_offline_cache()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-remote-");
        using var remoteStop = new CancellationTokenSource();
        Task<int>? serving = null;
        try
        {
            var remoteHome = Directory.CreateDirectory(Path.Combine(temp.FullName, "remote")).FullName;
            var desktopHome = Directory.CreateDirectory(Path.Combine(temp.FullName, "desktop")).FullName;
            var remoteRepo = Path.Combine(temp.FullName, "remote-repo");
            await IntegrationSocket.InitGitRepoAsync(remoteRepo);
            Directory.CreateDirectory(Path.Combine(remoteRepo, "src"));
            await File.WriteAllTextAsync(Path.Combine(remoteRepo, "src", "app.ts"), "export const remote = true;\n");

            var tokenFile = Path.Combine(remoteHome, "token");
            await File.WriteAllTextAsync(tokenFile, $"ASSEMBLY_TOKEN={Token}\n");
            var remoteLauncher = new FakeLauncher();
            var ready = new TaskCompletionSource<(Uri Address, EngineRuntime Runtime)>(TaskCreationOptions.RunContinuationsAsynchronously);
            serving = ServeRun.RunAsync(
                new ServeOptions(0, remoteHome, tokenFile, Path.Combine(remoteHome, "agents.json")),
                remoteLauncher,
                engineEffects: null,
                (address, runtime) => ready.TrySetResult((address, runtime)),
                remoteStop.Token);
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(IntegrationSocket.Wait) == serving)
                await serving;
            var remote = await ready.Task.WaitAsync(IntegrationSocket.Wait);

            await using var desktop = await DesktopBackend.StartAsync(
                desktopHome, Token, port: 0, new FakeLauncher(), TextWriter.Null,
                remote: new RemoteConfig(Route, remote.Address, Token));

            await desktop.Connections.ReadyAsync(Route);
            var mirrored = Assert.Single(desktop.Connections.CaptureMirrorOwners()).Mirror;
            var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCaughtUp() => caughtUp.TrySetResult();
            mirrored.CaughtUp += OnCaughtUp;
            try
            {
                if (await mirrored.CaptureLiveBindingAsync(default) is null)
                    await caughtUp.Task.WaitAsync(IntegrationSocket.Wait);
            }
            finally { mirrored.CaughtUp -= OnCaughtUp; }

            using var control = await IntegrationSocket.ConnectAsync(desktop.Address, "/socket", Token);
            using var bulk = await IntegrationSocket.ConnectAsync(desktop.Address, "/socket/bulk", Token);
            using var termSocket = await IntegrationSocket.ConnectAsync(desktop.Address, "/socket/terminal", Token);

            // 1. Add remote project and create remote session on the captured remote source.
            var source = await IntegrationSocket.CallAsync(control, 1, "sessions", "resolve_source", new { routeMachine = Route });
            var added = await IntegrationSocket.CallAsync(control, 2, "projects", "add", new { machine = Route, path = remoteRepo });
            var projectId = added.GetProperty("project").GetProperty("id").GetString()!;

            var created = await IntegrationSocket.CallAsync(control, 3, "sessions", "create", new
            {
                agent = "claude",
                clientId = "remote-flow-1",
                machine = Route,
                projectId,
                title = "Remote Flow Session",
                expectedSource = source
            });
            var sessionId = created.GetProperty("sessionId").GetString()!;

            // 2. Send a prompt that executes on the remote host and mirrors rows back to desktop.
            await IntegrationSocket.QueueTurnAsync(control, 10, sessionId, "Say hello from remote");
            var agent = await remoteLauncher.NextAsync();
            await agent.StartAsync(acpSessionId: "acp-remote-1");
            var prompt = await agent.ReadAsync("session/prompt");
            await agent.TextAsync("Hello from remote ServeRun.", messageId: "rm1", acpSessionId: "acp-remote-1");
            await agent.FinishAsync(prompt, """{"stopReason":"end_turn"}""");

            using var liveRows = await ApiTests.OpenRowsAsync(desktop.Address, Token, sessionId, after: 0);
            var syncedRows = await ApiTests.ReadUntilTurnEndsAsync(liveRows);
            Assert.Contains(syncedRows, r =>
                r.GetProperty("kind").GetString() == "message" &&
                r.GetProperty("payload").GetProperty("text").GetString() == "Hello from remote ServeRun.");

            // 3. Forward files/listBatch, git/status, and terminal/start across the live remote relay.
            var batch = await IntegrationSocket.CallAsync(control, 4, "files", "listBatch", new
            {
                session = sessionId,
                dirs = new[] { "", "src" },
                expectedSource = source
            });
            Assert.Contains(batch.GetProperty("directories").GetProperty("src").GetProperty("entries").EnumerateArray(),
                e => e.GetProperty("path").GetString() == "src/app.ts");

            var gitStatus = await IntegrationSocket.CallAsync(control, 5, "git", "status", new
            {
                session = sessionId,
                expectedSource = source
            });
            Assert.Equal("main", gitStatus.GetProperty("branch").GetString());
            Assert.Contains(gitStatus.GetProperty("files").EnumerateArray(), f => f.GetProperty("path").GetString() == "src/app.ts");

            var startedTerm = await IntegrationSocket.CallAsync(termSocket, 6, "terminal", "start", new
            {
                owner = sessionId,
                cols = 80,
                rows = 24
            });
            var termId = startedTerm.GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(termId));
            await IntegrationSocket.CallAsync(termSocket, 7, "terminal", "close", new { terminal = termId });

            await agent.CloseAsync();

            // 4. Stop remote ServeRun and verify Desktop serves the cached remote transcript offline.
            await remoteStop.CancelAsync();
            try { await serving.WaitAsync(IntegrationSocket.Wait); }
            catch (OperationCanceledException) { }
            serving = null;

            var offlinePage = await IntegrationSocket.CallAsync(bulk, 8, "rows", "after", new { session = sessionId, after = 0 });
            Assert.Contains(offlinePage.GetProperty("rows").EnumerateArray(), r =>
                r.GetProperty("kind").GetString() == "message" &&
                r.GetProperty("payload").GetProperty("text").GetString() == "Hello from remote ServeRun.");
        }
        finally
        {
            await remoteStop.CancelAsync();
            if (serving is not null)
            {
                try { await serving.WaitAsync(IntegrationSocket.Wait); }
                catch (OperationCanceledException) { }
            }
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task TwoHosts_mirror_recovers_after_transport_drop_without_losing_events()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        await hosts.Start();
        await hosts.StartMirror();

        hosts.Remote.Commit(3, "before-drop");
        await hosts.Reached(hosts.Remote.Through);
        Assert.Equal("before-drop", hosts.RowTitle);

        hosts.Remote.Endpoint.DropAll();
        hosts.Remote.Commit(4, "after-reconnect");
        await hosts.Reached(hosts.Remote.Through);
        Assert.Equal("after-reconnect", hosts.RowTitle);
    }
}

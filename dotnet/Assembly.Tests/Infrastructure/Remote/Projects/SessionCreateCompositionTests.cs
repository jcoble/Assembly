using System.Net.WebSockets;
using System.Text.Json;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Engine;
using Assembly.Engine.Hosting;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Remote;
using Assembly.Remote.Serve;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Support;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class SessionCreateCompositionTests
{
    [Fact]
    public async Task Actual_desktop_and_serve_hosts_create_and_reconcile_on_the_captured_remote_owner()
    {
        const string token = "session-composition-token";
        const string route = "workbox-test";
        var temporary = Directory.CreateTempSubdirectory("assembly-create-composition-").FullName;
        using var stop = new CancellationTokenSource();
        Task<int>? serving = null;
        try
        {
            var remoteHome = Directory.CreateDirectory(Path.Combine(temporary, "remote")).FullName;
            var desktopHome = Directory.CreateDirectory(Path.Combine(temporary, "desktop")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(temporary, "project")).FullName;
            var tokenFile = Path.Combine(remoteHome, "token");
            File.WriteAllText(tokenFile, $"ASSEMBLY_TOKEN={token}\n");
            var remoteLauncher = new FakeLauncher();
            var desktopLauncher = new FakeLauncher();
            var ready = new TaskCompletionSource<(Uri Address, EngineRuntime Runtime)>(TaskCreationOptions.RunContinuationsAsynchronously);
            serving = ServeRun.RunAsync(new(0, remoteHome, tokenFile, Path.Combine(remoteHome, "agents.json")),
                remoteLauncher, null, (address, runtime) => ready.TrySetResult((address, runtime)), stop.Token);
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(TimeSpan.FromSeconds(15)) == serving) await serving;
            var remote = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            EngineRuntime? desktopEngine = null;
            await using var desktop = await DesktopBackend.StartAsync(desktopHome, token, 0, desktopLauncher, TextWriter.Null,
                remote: new RemoteConfig(route, remote.Address, token), engineStarted: runtime => desktopEngine = runtime);
            Assert.NotNull(desktopEngine);
            Assert.NotEqual(desktopEngine.Machine, remote.Runtime.Machine);
            using var socket = await ApiTests.OpenOwnerSocketAsync(desktop.Address, token);
            await desktop.Connections.ReadyAsync(route);
            var mirrored = Assert.Single(desktop.Connections.CaptureMirrorOwners()).Mirror;
            var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Ready() => caughtUp.TrySetResult();
            mirrored.CaughtUp += Ready;
            try
            {
                if (await mirrored.CaptureLiveBindingAsync(default) is null)
                    await caughtUp.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally { mirrored.CaughtUp -= Ready; }
            var source = await Call(socket, 1, "sessions", "resolve_source", new { routeMachine = route });
            Assert.Equal(remote.Runtime.Machine, source.GetProperty("machine").GetString());
            Assert.Equal(route, source.GetProperty("routeMachine").GetString());
            Assert.True(source.GetProperty("generation").GetInt64() > 0);

            var created = await Call(socket, 2, "sessions", "create", new
            {
                agent = "claude",
                clientId = "composition-rootless",
                machine = route,
                title = "Rootless production composition",
                expectedSource = source
            });
            var session = AssertOwned(created, remote.Runtime.Machine);
            Assert.Null(created.GetProperty("projectId").GetString());
            var reconciled = await Call(socket, 3, "sessions", "byClient", new
            {
                clientId = "composition-rootless",
                machine = route,
                expectedSource = source
            });
            Assert.Equal(session, AssertOwned(reconciled, remote.Runtime.Machine));
            Assert.Equal(created.GetProperty("facts").GetRawText(), reconciled.GetProperty("facts").GetRawText());

            // Real desktop registry inspection forwards to this actual remote owner; no registry is copied there.
            var added = await Call(socket, 4, "projects", "add", new { machine = route, path = root });
            var project = added.GetProperty("project");
            var projectId = project.GetProperty("id").GetString()!;
            Assert.Equal(route, project.GetProperty("machine").GetString());
            Assert.Equal(root, project.GetProperty("rootPath").GetString());
            var associated = await Call(socket, 5, "sessions", "create", new
            {
                agent = "claude",
                clientId = "composition-project",
                machine = route,
                projectId,
                title = "Project production composition",
                expectedSource = source
            });
            var associatedSession = AssertOwned(associated, remote.Runtime.Machine);
            Assert.NotEqual(session, associatedSession);
            Assert.Equal(projectId, associated.GetProperty("projectId").GetString());
            Assert.Equal(root, associated.GetProperty("acceptedRoot").GetString());
            Assert.Equal(root, associated.GetProperty("facts").GetProperty("folder").GetString());
            Assert.False(associated.GetProperty("facts").GetProperty("managedCheckout").GetBoolean());
            var associatedReplay = await Call(socket, 6, "sessions", "byClient", new
            {
                clientId = "composition-project",
                machine = route,
                expectedSource = source
            });
            Assert.Equal(associatedSession, AssertOwned(associatedReplay, remote.Runtime.Machine));
            Assert.Equal(projectId, associatedReplay.GetProperty("projectId").GetString());
            Assert.Equal(root, associatedReplay.GetProperty("acceptedRoot").GetString());

            // The same IDs are accepted on the owner itself, not just present in a desktop display copy.
            using var owner = await ApiTests.OpenOwnerSocketAsync(remote.Address, token);
            var ownerReplay = await Call(owner, 1, "sessions", "byClient", new { clientId = "composition-project" });
            Assert.Equal(associatedSession, AssertOwned(ownerReplay, remote.Runtime.Machine));
            Assert.Equal(projectId, ownerReplay.GetProperty("projectId").GetString());
            Assert.Equal(root, ownerReplay.GetProperty("facts").GetProperty("folder").GetString());
            var ancestry = ((IEngineRuntime)desktopEngine).Read(scope =>
                desktopEngine.Commands.ReadKnownAncestry(scope, associatedSession), CancellationToken.None);
            Assert.NotNull(ancestry);
            var reference = Assert.Single(ancestry);
            Assert.Equal(associatedSession, reference.SessionId);
            Assert.Equal(remote.Runtime.Machine, reference.Machine);
            Assert.Equal("claude", reference.Provider);
            Assert.Null(reference.ParentId);
            Assert.Equal(0, remoteLauncher.Launches);
            Assert.Equal(0, desktopLauncher.Launches);
        }
        finally
        {
            stop.Cancel();
            try
            {
                if (serving is not null)
                    try { await serving.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (OperationCanceledException) { }
            }
            finally { Directory.Delete(temporary, recursive: true); }
        }
    }

    [Fact]
    public async Task Create_with_checkoutPath_launches_in_linked_worktree_and_refuses_unrelated_or_symlinked_paths()
    {
        const string token = "checkout-path-token";
        const string route = "workbox-test";
        var temporary = Directory.CreateTempSubdirectory("assembly-create-checkout-").FullName;
        using var stop = new CancellationTokenSource();
        Task<int>? serving = null;
        try
        {
            var remoteHome = Directory.CreateDirectory(Path.Combine(temporary, "remote")).FullName;
            var desktopHome = Directory.CreateDirectory(Path.Combine(temporary, "desktop")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(temporary, "repo")).FullName;
            var linkedWt = Path.Combine(temporary, "repo-wt");
            var unrelated = Directory.CreateDirectory(Path.Combine(temporary, "unrelated")).FullName;
            var symlinkWt = Path.Combine(temporary, "symlink-wt");

            var git = new GitCli();
            await new GitWriter(git).InitAsync(repo, default);
            await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n");
            Assert.Equal(0, (await git.RunAsync(repo, ["add", "README.md"], null, null, default)).ExitCode);
            Assert.Equal(0, (await git.RunAsync(repo, ["-c", "user.name=T", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-m", "init"], null, null, default)).ExitCode);
            Assert.Equal(0, (await git.RunAsync(repo, ["worktree", "add", "-b", "wt-override", linkedWt], null, null, default)).ExitCode);
            Directory.CreateSymbolicLink(symlinkWt, linkedWt);

            var tokenFile = Path.Combine(remoteHome, "token");
            File.WriteAllText(tokenFile, $"ASSEMBLY_TOKEN={token}\n");
            var ready = new TaskCompletionSource<(Uri Address, EngineRuntime Runtime)>(TaskCreationOptions.RunContinuationsAsynchronously);
            serving = ServeRun.RunAsync(new(0, remoteHome, tokenFile, Path.Combine(remoteHome, "agents.json")),
                new FakeLauncher(), null, (address, runtime) => ready.TrySetResult((address, runtime)), stop.Token);
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(TimeSpan.FromSeconds(15)) == serving) await serving;
            var remote = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            EngineRuntime? desktopEngine = null;
            await using var desktop = await DesktopBackend.StartAsync(desktopHome, token, 0, new FakeLauncher(), TextWriter.Null,
                remote: new RemoteConfig(route, remote.Address, token), engineStarted: runtime => desktopEngine = runtime);
            using var socket = await ApiTests.OpenOwnerSocketAsync(desktop.Address, token);
            await desktop.Connections.ReadyAsync(route);
            var mirrored = Assert.Single(desktop.Connections.CaptureMirrorOwners()).Mirror;
            var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Ready() => caughtUp.TrySetResult();
            mirrored.CaughtUp += Ready;
            try
            {
                if (await mirrored.CaptureLiveBindingAsync(default) is null)
                    await caughtUp.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally { mirrored.CaughtUp -= Ready; }

            // 1. Local project + checkoutPath in linked worktree succeeds; unrelated/symlink/rootless refused with invalid_folder.
            var localProject = (await Call(socket, 1, "projects", "add", new { machine = "local", path = repo })).GetProperty("project");
            var localProjectId = localProject.GetProperty("id").GetString()!;
            var localCreated = await Call(socket, 2, "sessions", "create", new
            {
                agent = "claude",
                clientId = "local-wt-create",
                projectId = localProjectId,
                checkoutPath = linkedWt,
                title = "Local WT Session"
            });
            AssertOwned(localCreated, desktopEngine!.Machine);
            Assert.Equal(localProjectId, localCreated.GetProperty("projectId").GetString());
            Assert.Equal(repo, localCreated.GetProperty("acceptedRoot").GetString());
            Assert.Equal(linkedWt, localCreated.GetProperty("facts").GetProperty("folder").GetString());

            AssertErrorCode(await ApiTests.SocketRequestAsync(socket, 3, "sessions", "create",
                JsonSerializer.Serialize(new { agent = "claude", clientId = "local-wt-bad-1", projectId = localProjectId, checkoutPath = unrelated })), "invalid_folder");
            AssertErrorCode(await ApiTests.SocketRequestAsync(socket, 4, "sessions", "create",
                JsonSerializer.Serialize(new { agent = "claude", clientId = "local-wt-bad-2", projectId = localProjectId, checkoutPath = symlinkWt })), "invalid_folder");
            AssertErrorCode(await ApiTests.SocketRequestAsync(socket, 5, "sessions", "create",
                JsonSerializer.Serialize(new { agent = "claude", clientId = "local-wt-bad-3", checkoutPath = linkedWt })), "invalid_folder");

            // 2. Remote project + checkoutPath in linked worktree succeeds; unrelated & symlink refused with invalid_folder.
            var source = await Call(socket, 6, "sessions", "resolve_source", new { routeMachine = route });
            var remoteProject = (await Call(socket, 7, "projects", "add", new { machine = route, path = repo })).GetProperty("project");
            var remoteProjectId = remoteProject.GetProperty("id").GetString()!;
            var remoteCreated = await Call(socket, 8, "sessions", "create", new
            {
                agent = "claude",
                clientId = "remote-wt-create",
                machine = route,
                projectId = remoteProjectId,
                checkoutPath = linkedWt,
                title = "Remote WT Session",
                expectedSource = source
            });
            AssertOwned(remoteCreated, remote.Runtime.Machine);
            Assert.Equal(remoteProjectId, remoteCreated.GetProperty("projectId").GetString());
            Assert.Equal(repo, remoteCreated.GetProperty("acceptedRoot").GetString());
            Assert.Equal(linkedWt, remoteCreated.GetProperty("facts").GetProperty("folder").GetString());

            AssertErrorCode(await ApiTests.SocketRequestAsync(socket, 9, "sessions", "create",
                JsonSerializer.Serialize(new { agent = "claude", clientId = "remote-wt-bad-1", machine = route, projectId = remoteProjectId, checkoutPath = unrelated, expectedSource = source })), "invalid_folder");
            AssertErrorCode(await ApiTests.SocketRequestAsync(socket, 10, "sessions", "create",
                JsonSerializer.Serialize(new { agent = "claude", clientId = "remote-wt-bad-2", machine = route, projectId = remoteProjectId, checkoutPath = symlinkWt, expectedSource = source })), "invalid_folder");
        }
        finally
        {
            stop.Cancel();
            try
            {
                if (serving is not null)
                    try { await serving.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (OperationCanceledException) { }
            }
            finally { Directory.Delete(temporary, recursive: true); }
        }
    }

    private static void AssertErrorCode(JsonElement frame, string expectedCode)
    {
        Assert.Equal("error", frame.GetProperty("t").GetString());
        Assert.Equal(expectedCode, frame.GetProperty("code").GetString());
    }

    private static async Task<JsonElement> Call(WebSocket socket, long id, string feature, string method, object args)
    {
        var frame = await ApiTests.SocketRequestAsync(socket, id, feature, method, JsonSerializer.Serialize(args));
        var type = frame.GetProperty("t").GetString();
        var code = frame.TryGetProperty("code", out var c) ? c.GetString() : null;
        var message = frame.TryGetProperty("message", out var m) ? m.GetString() : null;
        Assert.True(type == "result", $"{feature}/{method}: expected result; t={type}, code={code}, message={message}");
        return ApiTests.Result(frame);
    }

    private static string AssertOwned(JsonElement created, string machine)
    {
        var session = created.GetProperty("sessionId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(session));
        Assert.Equal(machine, created.GetProperty("facts").GetProperty("machine").GetString());
        Assert.Equal("claude", created.GetProperty("facts").GetProperty("agent").GetString());
        return session!;
    }
}

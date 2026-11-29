using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Processes;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.Terminal;
using Assembly.Remote.Serve;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Processes;

/// <summary>
/// Kind 3 tests: highest-level socket round-trips for <c>processes/listRuntimeContexts</c>, <c>processes/kill</c>,
/// and <c>sessions/createRunSession</c> locally, across real Desktop + Remote hosts with <see cref="ExpectedSource"/>
/// enforcement, and owner-only authorization refusal.
/// </summary>
public sealed class ProcessesSocketTests
{
    [Fact]
    public async Task Real_DesktopBackend_socket_round_trips_listRuntimeContexts_kill_and_createRunSession()
    {
        const string token = "processes-desktop-token";
        var temporary = Directory.CreateTempSubdirectory("assembly-proc-local-").FullName;
        var home = Directory.CreateDirectory(Path.Combine(temporary, "home")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(temporary, "workspace")).FullName;
        Process? server = null;
        try
        {
            EngineRuntime? desktopEngine = null;
            await using var backend = await DesktopBackend.StartAsync(
                home, token, 0, new FakeLauncher(), TextWriter.Null, engineStarted: runtime => desktopEngine = runtime);
            Assert.NotNull(desktopEngine);

            // Spawn an isolated listening TCP server inside the temp workspace and wait for its bound port on stdout.
            (server, var port) = await StartTcpListenerChildAsync(workspace);

            using var socket = await ApiTests.OpenOwnerSocketAsync(backend.Address, token);

            // 0. Unregistered folder is filtered out of listRuntimeContexts and NEVER authorizes processes/kill.
            var unregisteredList = await CallAsync(socket, 10, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = "unregistered", name = "unregistered", path = workspace } }
            });
            Assert.Equal("result", unregisteredList.GetProperty("t").GetString());
            Assert.Empty(unregisteredList.GetProperty("result").EnumerateArray().ToArray());

            var unregisteredKill = await CallAsync(socket, 11, "processes", "kill", new
            {
                pid = server.Id
            });
            Assert.Equal("result", unregisteredKill.GetProperty("t").GetString());
            Assert.False(unregisteredKill.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.False(server.HasExited);

            // Register the workspace as a local Assembly project (exact real user flow).
            var addedProject = await CallAsync(socket, 12, "projects", "add", new
            {
                machine = "local",
                path = workspace
            });
            Assert.Equal("result", addedProject.GetProperty("t").GetString());
            var localProjectId = addedProject.GetProperty("result").GetProperty("project").GetProperty("id").GetString()!;

            // 1. processes/listRuntimeContexts discovers the exact child PID and listening port inside the registered workspace.
            var listed = await CallAsync(socket, 1, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = "demo", name = "demo", path = workspace } }
            });
            Assert.Equal("result", listed.GetProperty("t").GetString());
            var contexts = listed.GetProperty("result").EnumerateArray().ToArray();
            var match = Assert.Single(contexts, item => item.GetProperty("pid").GetInt32() == server.Id && item.GetProperty("port").GetInt32() == port);
            Assert.Equal(workspace, match.GetProperty("cwd").GetString());
            Assert.Equal("demo", match.GetProperty("projectID").GetString());
            var discoveredCommand = match.GetProperty("command").GetString();
            Assert.False(string.IsNullOrWhiteSpace(discoveredCommand));

            // 2. processes/kill refuses mismatched expectedCommand and leaves the child alive.
            var mismatched = await CallAsync(socket, 2, "processes", "kill", new
            {
                pid = server.Id,
                expectedCommand = "definitely-not-python"
            });
            Assert.Equal("result", mismatched.GetProperty("t").GetString());
            Assert.False(mismatched.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.False(server.HasExited);

            // 3. processes/kill terminates ONLY the verified exact PID cleanly.
            var killed = await CallAsync(socket, 3, "processes", "kill", new
            {
                pid = server.Id,
                expectedCommand = discoveredCommand
            });
            Assert.Equal("result", killed.GetProperty("t").GetString());
            Assert.True(killed.GetProperty("result").GetProperty("ok").GetBoolean());
            using (var exitLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await server.WaitForExitAsync(exitLimit.Token);
            Assert.True(server.HasExited);

            var afterKill = await CallAsync(socket, 4, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = "demo", name = "demo", path = workspace } }
            });
            Assert.DoesNotContain(afterKill.GetProperty("result").EnumerateArray(),
                item => item.GetProperty("pid").GetInt32() == server.Id);

            // 4. sessions/createRunSession rejects traversal segments and invalid titles, and creates a real Engine session usable in rail/open_target/terminal.
            var badTraversal = await CallAsync(socket, 13, "sessions", "createRunSession", new
            {
                cwd = Path.Combine(workspace, "..", "escape"),
                title = "Escape"
            });
            Assert.Equal("error", badTraversal.GetProperty("t").GetString());
            Assert.Equal("bad_args", badTraversal.GetProperty("code").GetString());

            var badMultiline = await CallAsync(socket, 14, "sessions", "createRunSession", new
            {
                cwd = workspace,
                title = "Line 1\nLine 2"
            });
            Assert.Equal("error", badMultiline.GetProperty("t").GetString());
            Assert.Equal("bad_args", badMultiline.GetProperty("code").GetString());

            var badLongTitle = await CallAsync(socket, 15, "sessions", "createRunSession", new
            {
                cwd = workspace,
                title = new string('x', 201)
            });
            Assert.Equal("error", badLongTitle.GetProperty("t").GetString());
            Assert.Equal("bad_args", badLongTitle.GetProperty("code").GetString());

            var created = await CallAsync(socket, 5, "sessions", "createRunSession", new
            {
                stackId = "stack-dev",
                cwd = workspace,
                script = "echo run-ok",
                title = "Dev server",
                projectId = localProjectId
            });
            Assert.Equal("result", created.GetProperty("t").GetString());
            var sessionId = created.GetProperty("result").GetProperty("sessionId").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(sessionId));
            Assert.Equal(workspace, created.GetProperty("result").GetProperty("folder").GetString());
            Assert.Equal("Dev server", created.GetProperty("result").GetProperty("title").GetString());

            // Subfolder inside a registered local project also retains its projectId.
            var subWorkspace = Directory.CreateDirectory(Path.Combine(workspace, "app")).FullName;
            var subCreated = await CallAsync(socket, 16, "sessions", "createRunSession", new
            {
                stackId = "stack-sub",
                cwd = subWorkspace,
                title = "Subfolder Dev",
                projectId = localProjectId
            });
            Assert.Equal("result", subCreated.GetProperty("t").GetString());
            var subSessionId = subCreated.GetProperty("result").GetProperty("sessionId").GetString()!;
            Assert.Equal(localProjectId, subCreated.GetProperty("result").GetProperty("projectId").GetString());

            var sessionsState = await SubscribeStateAsync(socket, 17, "sessions");
            Assert.Contains(sessionsState.GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("item").GetProperty("sessionId").GetString() == subSessionId &&
                         entry.GetProperty("item").GetProperty("projectId").GetString() == localProjectId);

            var rail = await CallAsync(socket, 6, "sessions", "rail", new { limit = 50 });
            Assert.Contains(rail.GetProperty("result").GetProperty("sessions").EnumerateArray(),
                entry => entry.GetProperty("sessionId").GetString() == sessionId &&
                         entry.GetProperty("agent").GetString() == "run");

            var openTarget = await CallAsync(socket, 7, "sessions", "open_target", new
            {
                kind = "engine",
                machine = desktopEngine.Machine,
                session = sessionId,
                requestId = 1
            });
            Assert.Equal("result", openTarget.GetProperty("t").GetString());
            Assert.Equal(sessionId, openTarget.GetProperty("result").GetProperty("sessionId").GetString());
            Assert.Equal(workspace, openTarget.GetProperty("result").GetProperty("checkoutRoot").GetString());

            using var terminalSocket = await OpenTerminalSocketAsync(backend.Address, token);
            var started = await CallAsync(terminalSocket, 8, "terminal", "start", new
            {
                owner = sessionId,
                command = "echo run-session-terminal-ok"
            });
            Assert.Equal("result", started.GetProperty("t").GetString());
            var terminalId = started.GetProperty("result").GetProperty("id").GetString()!;
            Assert.Equal(workspace, started.GetProperty("result").GetProperty("cwd").GetString());

            var closed = await CallAsync(terminalSocket, 9, "terminal", "close", new { terminal = terminalId });
            Assert.Equal("result", closed.GetProperty("t").GetString());
        }
        finally
        {
            if (server is not null)
            {
                try
                {
                    if (!server.HasExited) server.Kill(entireProcessTree: true);
                    await server.WaitForExitAsync(CancellationToken.None);
                }
                catch (InvalidOperationException) { }
                server.Dispose();
            }
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public async Task Remote_forwarding_routes_processes_and_run_sessions_with_expectedSource_and_refuses_stale_source()
    {
        const string token = "processes-remote-token";
        const string route = "workbox-test";
        var temporary = Directory.CreateTempSubdirectory("assembly-proc-remote-").FullName;
        var remoteHome = Directory.CreateDirectory(Path.Combine(temporary, "remote")).FullName;
        var desktopHome = Directory.CreateDirectory(Path.Combine(temporary, "desktop")).FullName;
        var remoteWorkspace = Directory.CreateDirectory(Path.Combine(temporary, "remote-workspace")).FullName;
        using var stop = new CancellationTokenSource();
        Task<int>? serving = null;
        Process? server = null;
        try
        {
            var tokenFile = Path.Combine(remoteHome, "token");
            File.WriteAllText(tokenFile, $"ASSEMBLY_TOKEN={token}\n");
            var ready = new TaskCompletionSource<(Uri Address, EngineRuntime Runtime)>(TaskCreationOptions.RunContinuationsAsynchronously);
            serving = ServeRun.RunAsync(
                new(0, remoteHome, tokenFile, Path.Combine(remoteHome, "agents.json")),
                new FakeLauncher(),
                null,
                (address, runtime) => ready.TrySetResult((address, runtime)),
                stop.Token);
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(TimeSpan.FromSeconds(15)) == serving) await serving;
            var remote = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));

            await using var desktop = await DesktopBackend.StartAsync(
                desktopHome,
                token,
                0,
                new FakeLauncher(),
                TextWriter.Null,
                remote: new RemoteConfig(route, remote.Address, token));

            await desktop.Connections.ReadyAsync(route);
            var mirrored = Assert.Single(desktop.Connections.CaptureMirrorOwners()).Mirror;
            var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void MirrorReady() => caughtUp.TrySetResult();
            mirrored.CaughtUp += MirrorReady;
            try
            {
                if (await mirrored.CaptureLiveBindingAsync(default) is null)
                    await caughtUp.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally { mirrored.CaughtUp -= MirrorReady; }

            using var socket = await ApiTests.OpenOwnerSocketAsync(desktop.Address, token);
            var resolved = await CallAsync(socket, 1, "sessions", "resolve_source", new { routeMachine = route });
            Assert.Equal("result", resolved.GetProperty("t").GetString());
            var source = resolved.GetProperty("result");

            // Stale expectedSource is rejected before reaching the remote host.
            var stale = await CallAsync(socket, 2, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = "r1", name = "remote-workspace", path = remoteWorkspace } },
                machine = route,
                expectedSource = new
                {
                    machine = source.GetProperty("machine").GetString(),
                    generation = source.GetProperty("generation").GetInt64() + 99,
                    routeMachine = route
                }
            });
            Assert.Equal("error", stale.GetProperty("t").GetString());
            Assert.Equal("source_changed", stale.GetProperty("code").GetString());

            // Unregistered remote folder is filtered out by Desktop before forwarding to ServeRun and never authorizes kill.
            (server, var port) = await StartTcpListenerChildAsync(remoteWorkspace);
            var unregisteredRemoteList = await CallAsync(socket, 30, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = "r1", name = "remote-workspace", path = remoteWorkspace } },
                machine = route,
                expectedSource = source
            });
            Assert.Equal("result", unregisteredRemoteList.GetProperty("t").GetString());
            Assert.Empty(unregisteredRemoteList.GetProperty("result").EnumerateArray().ToArray());

            var unregisteredRemoteKill = await CallAsync(socket, 31, "processes", "kill", new
            {
                pid = server.Id,
                machine = route,
                expectedSource = source
            });
            Assert.Equal("result", unregisteredRemoteKill.GetProperty("t").GetString());
            Assert.False(unregisteredRemoteKill.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.False(server.HasExited);

            // Register the remote folder on Desktop so forwarding authorizes scanning and killing its listener.
            var addedRemoteProject = await CallAsync(socket, 32, "projects", "add", new
            {
                machine = route,
                path = remoteWorkspace
            });
            Assert.Equal("result", addedRemoteProject.GetProperty("t").GetString());
            var remoteProjectId = addedRemoteProject.GetProperty("result").GetProperty("project").GetProperty("id").GetString()!;

            // Valid remote forwarding discovers and kills the remote listener process.
            var remoteListed = await CallAsync(socket, 3, "processes", "listRuntimeContexts", new
            {
                projects = new[] { new { id = remoteProjectId, name = "remote-workspace", path = remoteWorkspace } },
                machine = route,
                expectedSource = source
            });
            Assert.Equal("result", remoteListed.GetProperty("t").GetString());
            var match = Assert.Single(remoteListed.GetProperty("result").EnumerateArray(),
                item => item.GetProperty("pid").GetInt32() == server.Id && item.GetProperty("port").GetInt32() == port);

            var remoteKilled = await CallAsync(socket, 4, "processes", "kill", new
            {
                pid = server.Id,
                expectedCommand = match.GetProperty("command").GetString(),
                machine = route,
                expectedSource = source
            });
            Assert.Equal("result", remoteKilled.GetProperty("t").GetString());
            Assert.True(remoteKilled.GetProperty("result").GetProperty("ok").GetBoolean());
            using (var exitLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await server.WaitForExitAsync(exitLimit.Token);

            // Creating a remote Run session records Desktop's facade (preserving projectId) so RoutedTerminals routes to workbox-test.
            var created = await CallAsync(socket, 5, "sessions", "createRunSession", new
            {
                stackId = "remote-stack",
                cwd = remoteWorkspace,
                script = "echo remote-run",
                title = "Remote Dev",
                machine = route,
                projectId = remoteProjectId,
                expectedSource = source
            });
            Assert.Equal("result", created.GetProperty("t").GetString());
            var runSessionId = created.GetProperty("result").GetProperty("sessionId").GetString()!;
            Assert.Equal(route, created.GetProperty("result").GetProperty("machine").GetString());

            var remoteSessions = await SubscribeStateAsync(socket, 33, "sessions");
            Assert.Contains(remoteSessions.GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("item").GetProperty("sessionId").GetString() == runSessionId &&
                         entry.GetProperty("item").GetProperty("projectId").GetString() == remoteProjectId);

            using var terminalSocket = await OpenTerminalSocketAsync(desktop.Address, token);
            var started = await CallAsync(terminalSocket, 6, "terminal", "start", new
            {
                owner = runSessionId,
                command = "echo remote-terminal-ok"
            });
            Assert.Equal("result", started.GetProperty("t").GetString());
            var qualifiedId = started.GetProperty("result").GetProperty("id").GetString()!;
            Assert.StartsWith("assembly-remote-terminal://workbox-test/", qualifiedId, StringComparison.Ordinal);

            var closed = await CallAsync(terminalSocket, 7, "terminal", "close", new { terminal = qualifiedId });
            Assert.Equal("result", closed.GetProperty("t").GetString());
        }
        finally
        {
            if (server is not null)
            {
                try
                {
                    if (!server.HasExited) server.Kill(entireProcessTree: true);
                    await server.WaitForExitAsync(CancellationToken.None);
                }
                catch (InvalidOperationException) { }
                server.Dispose();
            }
            stop.Cancel();
            if (serving is not null)
            {
                try { await serving; }
                catch (OperationCanceledException) { }
            }
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public async Task Non_owner_peer_is_refused_with_forbidden()
    {
        using var dbFile = new TempDatabase();
        using var db = TestDatabase.Open(dbFile.Path);
        var topics = new TopicSet();
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.GetTempPath());
        var projects = new ProjectStore(db, TimeProvider.System);
        await using var engine = EngineRuntime.Start(db, topics, TimeProvider.System, new Assembly.Engine.Sessions.SessionLimits(() => 4, () => 8));
        await using var terminals = new TerminalHost(new UnixPtyStarter(), topics, TimeProvider.System, ("/bin/sh", null));
        var feature = new ProcessesFeature(db, engine, sessions, projects, terminals, TimeProvider.System);
        var registry = new CapturingRegistry();
        feature.Register(registry);

        var phoneContext = new CallContext(CancellationToken.None, "phone-conn", Peer: new PhonePeer("phone-1"));

        var listError = await Assert.ThrowsAsync<CallFailed>(() =>
            registry.InvokeReadAsync("processes/listRuntimeContexts", new ListRuntimeContextsArgs(), phoneContext));
        Assert.Equal("forbidden", listError.Reason);

        var killError = await Assert.ThrowsAsync<CallFailed>(() =>
            registry.InvokeWriteAsync("processes/kill", new KillProcessArgs(12345), phoneContext));
        Assert.Equal("forbidden", killError.Reason);

        var createError = await Assert.ThrowsAsync<CallFailed>(() =>
            registry.InvokeWriteAsync("sessions/createRunSession", new CreateRunSessionArgs("s1", Path.GetTempPath()), phoneContext));
        Assert.Equal("forbidden", createError.Reason);
    }

    private static async Task<(Process Process, int Port)> StartTcpListenerChildAsync(string workingDirectory)
    {
        var info = new ProcessStartInfo("python3")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add("-u");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(
            "import signal, socket, sys\n" +
            "s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)\n" +
            "s.bind(('127.0.0.1', 0))\n" +
            "s.listen(5)\n" +
            "print(s.getsockname()[1], flush=True)\n" +
            "signal.signal(signal.SIGTERM, lambda *_: sys.exit(0))\n" +
            "while True:\n" +
            "    try:\n" +
            "        conn, _ = s.accept()\n" +
            "        conn.close()\n" +
            "    except KeyboardInterrupt:\n" +
            "        break\n");

        var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start python3 listener");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var portLine = await process.StandardOutput.ReadLineAsync(deadline.Token);
        if (!int.TryParse(portLine?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            var err = await process.StandardError.ReadToEndAsync(CancellationToken.None);
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"python3 listener did not print port: {err}");
        }
        return (process, port);
    }

    private static async Task<ClientWebSocket> OpenTerminalSocketAsync(Uri address, string token)
    {
        var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}/socket/terminal"), deadline.Token);
        await SendAsync(socket, new { t = "hello", protocol = 1, token });
        var welcome = await ReadAsync(socket);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return socket;
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket socket, int id, string feature, string method, object args)
    {
        await SendAsync(socket, new { t = "call", id, feature, method, args });
        while (true)
        {
            var frame = await ReadAsync(socket);
            if (frame.TryGetProperty("id", out var frameId) && frameId.GetInt32() == id)
                return frame;
        }
    }

    private static async Task<JsonElement> SubscribeStateAsync(ClientWebSocket socket, int id, string topic)
    {
        await SendAsync(socket, new { t = "sub", id, topic });
        while (true)
        {
            var frame = await ReadAsync(socket);
            if (frame.GetProperty("t").GetString() == "state" &&
                frame.TryGetProperty("sub", out var subId) && subId.GetInt32() == id)
                return frame;
        }
    }

    private static Task SendAsync(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private sealed class CapturingRegistry : ICallRegistry
    {
        private readonly Dictionary<string, Func<object, CallContext, Task<object?>>> _reads = [];
        private readonly Dictionary<string, Func<object, CallContext, Task<object?>>> _writes = [];

        public CallKind? KindOf(string feature, string method) => null;
        public void Read<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false) =>
            _reads[$"{feature}/{method}"] = async (input, call) => await handler((TArgs)input, call);
        public void Write<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<Func<Assembly.Application.Common.Database.IWriteScope, TResult>>> handler,
            Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false) =>
            _writes[$"{feature}/{method}"] = async (input, call) => await handler((TArgs)input, call);
        public void Save<TValue>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> value,
            Action<string, TValue, Assembly.Application.Common.Database.IWriteScope> save)
        { }
        public void Closed(Action<string> connection)
        { }
        public void Topic<TItem>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TItem> item, Func<TItem, string> key,
            Func<string?, CallContext, IReadOnlyList<TItem>> state, bool terminal = false)
        { }
        public void Topic<TItem>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TItem> item, Func<TItem, string> key,
            Func<string?, CallContext, IReadOnlyList<TItem>> state, Action<string, CallContext> opened,
            Func<string?, CallContext, IExpectedSourceGuard?> source)
        { }
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state,
            Action<string, CallContext>? opened = null)
        { }
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state,
            Action<string, CallContext>? opened, Assembly.Application.Features.Chat.Rows.IRowSourceBindings sources)
        { }

        public Task<object?> InvokeReadAsync(string key, object args, CallContext call) => _reads[key](args, call);
        public Task<object?> InvokeWriteAsync(string key, object args, CallContext call) => _writes[key](args, call);
    }
}

using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Engine;
using System.Text.Json;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Topics = Assembly.Infrastructure.Topics.Topics;

using Assembly.Tests.Support;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class RemoteConnectionsTests
{
    [Fact]
    public async Task The_startup_snapshot_names_the_connected_machine()
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        using var hub = new LiveHub(RowStore.Open(db));
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: (_, _) => Task.FromResult<(RemoteConfig, IAsyncDisposable?)>(
                (new("ssh-host", new Uri("http://127.0.0.1:1"), "token"), null)));
        Assert.Null(connections.StartupSnapshot("saved-box"));
        connections.Start(new("saved-box", "ssh-host"));
        await connections.ReadyAsync("saved-box");
        var snapshot = connections.StartupSnapshot("saved-box")!.Value;
        Assert.Equal("saved-box", snapshot.Config.Name);
        Assert.Equal(new Uri("http://127.0.0.1:1"), snapshot.Config.Address);
        Assert.Equal("token", snapshot.Config.Token);
        Assert.Same(machines.Named("saved-box"), snapshot.Machine);
        snapshot.Unreachable();
        Assert.Equal("Board connection closed", status.Items.Single(item => item.Name == "saved-box").Reason);
    }

    [Theory]
    [InlineData("pr109 no such host", "couldn't reach pr109 no such host over ssh (ssh exit 255)")]
    // -V exits successfully without connecting or producing a token.
    [InlineData("-V", "-V has no token in ~/test/env (ssh exit 0)")]
    public async Task Token_read_distinguishes_ssh_failure_from_a_missing_token(string host, string expected)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteTunnel.ReadTokenAsync(host, "test/env", CancellationToken.None));
        Assert.Equal(expected, error.Message);
    }

    // Pins: sessions-list#12
    [Fact]
    public async Task ConnectOnAConnectedMachineRetriesItsTunnelNow()
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        using var hub = new LiveHub(RowStore.Open(db));
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        await using var stub = new StubRemote();
        await stub.StartAsync();
        var log = new SharedLog();
        await using var tunnel = new RemoteTunnel("/bin/sh", ["-c", "exit 3"], log);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: (profile, _) => Task.FromResult<(RemoteConfig, IAsyncDisposable?)>(
                (new(profile.Name, stub.Address, "token"), tunnel)));
        store.Import(new("box", "host"));
        await connections.ConnectionAsync("box", true, CancellationToken.None);
        await log.WrittenAsync("again in 4 s");
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // Again until it lands: the wait may begin just after the line is logged.
        while (tunnel.Starts < 4)
        {
            await connections.ConnectionAsync("box", true, CancellationToken.None);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5), "tunnel did not restart");
            await Task.Delay(20);
        }

        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(2), $"it started again after {waited.Elapsed}");
    }

    [Theory]
    [InlineData("update")]
    [InlineData("disconnect")]
    [InlineData("remove")]
    [InlineData("shutdown")]
    public async Task Lifecycle_cancels_running_setup_even_with_a_connect_queued(string operation)
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        using var hub = new LiveHub(RowStore.Open(db));
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: async (_, cancel) =>
            {
                if (started.Task.IsCompleted) throw new InvalidOperationException("replacement offline");
                started.SetResult();
                try { await release.Task.WaitAsync(cancel); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled.TrySetResult(); throw; }
                finally { cleaned.TrySetResult(); }
                throw new InvalidOperationException("setup released");
            });
        store.Import(new("box", "host"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = connections.ConnectionAsync("box", true, CancellationToken.None);
        Task transition;
        if (operation == "update") { store.Import(new("box", "edited")); transition = connections.ReadyAsync("box"); }
        else if (operation == "remove")
        {
            db.Writer.Write("test.remove", scope => { store.Remove(scope, "box"); return 0; });
            transition = connections.ReadyAsync("box");
        }
        else transition = operation == "shutdown" ? connections.DisposeAsync().AsTask()
            : connections.ConnectionAsync("box", false, CancellationToken.None);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await transition.WaitAsync(TimeSpan.FromSeconds(5));
            await queued;
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Connecting_an_active_machine_preserves_in_flight_session_calls_and_routing()
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        using var hub = new LiveHub(RowStore.Open(db));
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        sessions.Add("existing", "codex", "repo", "box");
        var session = sessions.Get("existing")!;
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        await using var stub = new StubRemote();
        await stub.StartAsync();
        var opens = 0;
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: (profile, cancel) =>
            {
                Interlocked.Increment(ref opens);
                return Task.FromResult<(RemoteConfig, IAsyncDisposable?)>((new(profile.Name, stub.Address, "token"), new DisposalReceipt(disposed)));
            });
        store.Import(new("box", "host"));
        await connections.ConnectionAsync("box", true, CancellationToken.None);
        var active = machines.For(session);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stub.BeforeConfig = async cancel =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancel);
        };
        var config = active.ConfigAsync(session, CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await connections.ConnectionAsync("box", true, CancellationToken.None);
            Assert.Same(active, machines.For(session));
            Assert.Equal(1, opens);
            Assert.False(disposed.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal("remote", (await config).Choices["where"]);
        }
        Assert.Same(active, machines.For(session));
    }

    [Fact]
    public async Task Profiles_defaults_updates_and_removal_survive_reopening_SQLite()
    {
        using var file = new TempDatabase();
        using (var db = TestDatabase.Open(file.Path))
        {
            var store = new MachineStore(db);
            store.Import(new("box", "first"));
            store.Import(new("second", "other", 9837, "other/env"));
            store.Import(new("box", "edited", 9847, "edited/env"));
            db.Writer.Write("test.remove", scope => { store.Remove(scope, "second"); return 0; });
        }
        using (var db = TestDatabase.Open(file.Path))
        {
            var profiles = new MachineStore(db).All(CancellationToken.None);
            Assert.Equal([new SavedMachine("box", "edited", 9847, "edited/env")], profiles);
            new MachineStore(db).Import(new("defaults", "host"));
        }
        using var reopened = TestDatabase.Open(file.Path);
        Assert.Equal(new SavedMachine("defaults", "host"), new MachineStore(reopened).Get("defaults", CancellationToken.None));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Runtime_registration_restart_disconnect_reconnect_and_removal_route_existing_sessions()
    {
        using var file = new TempDatabase();
        await using var first = new StubRemote();
        await using var second = new StubRemote();
        first.Reply = (feature, method) => OwnerReply(first, "connection-first", feature, method);
        second.Reply = (feature, method) => OwnerReply(second, "connection-second", feature, method);
        static string? OwnerReply(StubRemote remote, string client, string feature, string method)
        {
            if (feature != "send" || method != "send") return null;
            Interlocked.Increment(ref remote.SendHits);
            return JsonSerializer.Serialize(new OwnerPromptAccepted("existing", "prompt/existing/" + client,
                client, "queued", 1, 1, 0, null), SessionsJson.Default.OwnerPromptAccepted);
        }
        await first.StartAsync();
        await second.StartAsync();
        for (var restart = 0; restart < 2; restart++)
        {
            var topics = new Topics();
            using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
            var rows = RowStore.Open(db);
            using var hub = new LiveHub(rows);
            var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
            global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var local = new FakeMachine(null, sessions);
            var machines = new MachineSet(local);
            var status = new MachineStatus(topics, []);
            var store = new MachineStore(db);
            var opens = 0;
            await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
            await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
                feature, open: (profile, cancel) =>
                {
                    cancel.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref opens);
                    return Task.FromResult<(RemoteConfig, IAsyncDisposable?)>((new(profile.Name, profile.Ssh == "first" ? first.Address : second.Address, "token"), null));
                });
            connections.Start();
            if (restart == 0)
            {
                store.Import(new("box", "first"));
                sessions.Add("existing", "claude", "repo", "box");
            }
            await connections.ConnectionAsync("box", true, CancellationToken.None);
            var session = sessions.Get("existing")!;
            Assert.Equal("remote", (await machines.For(session).ConfigAsync(session, CancellationToken.None)).Choices["where"]);
            Assert.Equal("remote", (await machines.For(session).SetConfigAsync(session, "model", "chosen", CancellationToken.None)).Choices["where"]);
            await Assert.IsType<RemoteMachine>(machines.For(session)).ReadMirrorOwnerAsync(CancellationToken.None);
            var accepted = await Assert.IsType<RemoteMachine>(machines.For(session)).SendOwnerPromptAsync(
                new(session.SessionId, "hello", restart == 0 ? "connection-first" : "connection-second", [], null), CancellationToken.None);
            Assert.Equal("queued", accepted.State);
            Assert.Null(accepted.RunId);
            Assert.Empty(local.Asked);
            await connections.ConnectionAsync("box", false, CancellationToken.None);
            var disconnectedOpens = opens;
            Assert.Throws<MachineUnreachable>(() => machines.For(session));
            Assert.Equal("disconnected", status.Items.Single(item => item.Name == "box").Reason);
            Assert.NotNull(store.Get("box", CancellationToken.None));
            for (var tick = 0; tick < 30; tick++) feature.Tick(true);
            await connections.ReadyAsync("box");
            Assert.Equal(disconnectedOpens, opens);
            Assert.Null(machines.Named("box"));
            store.Import(new("box", "second"));
            await connections.ConnectionAsync("box", true, CancellationToken.None);
            await Assert.IsType<RemoteMachine>(machines.For(session)).ReadMirrorOwnerAsync(CancellationToken.None);
            accepted = await Assert.IsType<RemoteMachine>(machines.For(session)).SendOwnerPromptAsync(
                new(session.SessionId, "edited", "connection-second", [], null), CancellationToken.None);
            Assert.Equal("queued", accepted.State);
            Assert.Null(accepted.RunId);
            Assert.True(second.SendHits > 0);
            if (restart == 0) await connections.ConnectionAsync("box", false, CancellationToken.None);
            if (restart == 1)
            {
                db.Writer.Write("test.remove", scope => { store.Remove(scope, "box"); return 0; });
                // Connect is rejected once the committed profile is gone; shutdown awaits the queued removal.
                await Assert.ThrowsAsync<Assembly.Application.Common.Calls.CallFailed>(async () => await connections.ConnectionAsync("box", true, CancellationToken.None));
                await connections.DisposeAsync();
                Assert.Throws<MachineUnreachable>(() => machines.For(session));
                Assert.NotNull(sessions.Get("existing"));
                Assert.Empty(local.Asked);
            }
        }
        using var final = TestDatabase.Open(file.Path);
        Assert.Empty(new MachineStore(final).All(CancellationToken.None));
    }

    [Fact]
    public async Task Import_flags_win_each_start_preserve_other_profiles_and_recreate_removed_profile()
    {
        using var file = new TempDatabase();
        for (var launch = 0; launch < 3; launch++)
        {
            var topics = new Topics();
            using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
            var store = new MachineStore(db);
            if (launch == 0) store.Import(new("other", "untouched"));
            var rows = RowStore.Open(db);
            using var hub = new LiveHub(rows);
            var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
            global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var machines = new MachineSet(new FakeMachine(null, sessions));
            var status = new MachineStatus(topics, []);
            var attempting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
            await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
                feature, open: async (profile, cancel) =>
                {
                    attempting.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancel);
                    throw new InvalidOperationException();
                });
            var options = global::Assembly.Desktop.Serve.DesktopOptions.Parse(["--remote", "workbox-test", "--remote-port", (9837 + launch).ToString(), "--remote-token-file", $"test/{launch}"])!;
            var expected = new SavedMachine(options.Remote!, options.Remote!, options.RemotePort, options.RemoteTokenFile);
            connections.Start(expected);
            // Startup returns even though a connection attempt cannot finish.
            await attempting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, store.Get("workbox-test", CancellationToken.None));
            Assert.NotNull(store.Get("other", CancellationToken.None));
            Assert.NotNull(machines.Named(null));
            if (launch == 1) db.Writer.Write("test.remove", scope => { store.Remove(scope, "workbox-test"); return 0; });
        }
    }

    [Theory]
    [InlineData("update")]
    [InlineData("disconnect")]
    [InlineData("remove")]
    public async Task Old_connection_work_is_disposed_and_cannot_publish_for_its_replacement(string operation)
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        var rows = RowStore.Open(db);
        using var hub = new LiveHub(rows);
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        sessions.Add("running", "claude", "repo", "box");
        sessions.Add("helper", "codex", "repo", "box", "running", helper: true);
        // The copied unfinished turn must be followed again after a connect.
        db.Writer.Write("test.running", scope => scope.Execute("INSERT INTO rows(session_id, seq, run_id, kind, payload, created_at) VALUES ('running', 1, 'r1', 'turn', '{\"state\":\"started\"}', 1); INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at) VALUES ('running', 2, 'r1', 'helper-item', 'subagent', '{\"sessionId\":\"helper\",\"state\":\"running\"}', 2);"));
        await using var stub = new StubRemote();
        await stub.StartAsync();
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: (profile, cancel) =>
                Task.FromResult<(RemoteConfig, IAsyncDisposable?)>((new(profile.Name, stub.Address, "token"), new DisposalReceipt(disposed))));
        store.Import(new("box", "host"));
        await connections.ConnectionAsync("box", true, CancellationToken.None);
        await stub.LiveSeenAsync("running").WaitAsync(TimeSpan.FromSeconds(5));
        await stub.LiveSeenAsync("helper").WaitAsync(TimeSpan.FromSeconds(5));
        var oldStatus = status.ForProbe("box");
        if (operation == "update")
        {
            store.Import(new("box", "edited"));
            await connections.ConnectionAsync("box", true, CancellationToken.None);
        }
        else if (operation == "disconnect") await connections.ConnectionAsync("box", false, CancellationToken.None);
        else db.Writer.Write("test.remove", scope => { store.Remove(scope, "box"); return 0; });
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connections.DisposeAsync();
        await stub.SettledAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, stub.LiveOpen);
        Assert.NotNull(sessions.Get("running"));
        Assert.Equal(2, rows.RowsAfter("running", 0).Count);
        var before = status.Items;
        oldStatus.Unreachable("box", "stale callback");
        Assert.Same(before, status.Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Profile_writes_retire_old_status_callbacks_before_the_committed_change(bool remove)
    {
        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db) { Status = status };
        store.Import(new("box", "old"));
        status.Profile(new("box", "old"));
        var old = status.Scope("box");
        var published = new List<string>();
        var subscription = topics.Subscribe("machines", null, _ => { }, (_, json) => published.Add(json));
        if (remove) db.Writer.Write("test.remove", scope => { store.Remove(scope, "box"); return 0; });
        else store.Import(new("box", "new"));
        old.Reachable("box");
        old.Unreachable("box", "late failure");
        status.ForProbe("box").Unreachable("box", "late probe timeout");
        Assert.Single(published);
        if (remove) Assert.Equal("null", published[0]);
        else Assert.Contains("\"ssh\":\"new\"", published[0]);
        topics.Unsubscribe(subscription);
    }

    [Fact]
    public void MachineStore_rejects_duplicate_ssh_port_across_distinct_names_while_allowing_edits_and_different_ports()
    {
        using var file = new TempDatabase();
        using var db = TestDatabase.Open(file.Path);
        var store = new MachineStore(db);

        store.Import(new("workbox", "Workbox-Test", 9797));

        // Same normalized (ssh, port) under a different name must be rejected with duplicate_machine.
        var dup = Assert.Throws<Assembly.Application.Common.Calls.CallFailed>(() =>
            store.Import(new("workbox-dup", "  workbox-test  ", 9797)));
        Assert.Equal("duplicate_machine", dup.Reason);
        Assert.Contains("workbox", dup.Message, StringComparison.Ordinal);

        // Editing the same machine name is allowed.
        store.Import(new("workbox", "workbox-test", 9797));

        // Same SSH host on a different port is allowed.
        store.Import(new("workbox-alt-port", "workbox-test", 9807));
        Assert.Equal(2, store.All(CancellationToken.None).Count);
    }

    [Fact]
    public async Task RemoteTunnel_and_RemoteConnections_distinguish_host_not_installed_from_ssh_unreachable()
    {
        var notInstalled = Assert.Throws<RemoteHostNotInstalledException>(() =>
            RemoteTunnel.ParseTokenOrThrow("workbox-test", SavedMachine.InstalledTokenFile, exitCode: 1, output: ""));
        Assert.Equal(RemoteTunnel.HostNotInstalledReason, notInstalled.Data[RemoteTunnel.ReasonCodeKey]);
        Assert.Contains("isn't installed", notInstalled.Message, StringComparison.OrdinalIgnoreCase);

        var unreachable = Assert.Throws<InvalidOperationException>(() =>
            RemoteTunnel.ParseTokenOrThrow("workbox-test", SavedMachine.InstalledTokenFile, exitCode: 255, output: ""));
        Assert.Equal(RemoteTunnel.SshUnreachableReason, unreachable.Data[RemoteTunnel.ReasonCodeKey]);

        Assert.Equal("secret-tok", RemoteTunnel.ParseTokenOrThrow("workbox-test", SavedMachine.InstalledTokenFile, exitCode: 0, output: "ASSEMBLY_TOKEN=secret-tok\n"));

        using var file = new TempDatabase();
        var topics = new Topics();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, topics);
        using var hub = new LiveHub(RowStore.Open(db));
        var sessions = SessionStore.Open(db, TimeProvider.System, "checkouts");
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var machines = new MachineSet(new FakeMachine(null, sessions));
        var status = new MachineStatus(topics, []);
        var store = new MachineStore(db);
        await using var feature = new MachinesFeature(machines, status, () => { }, TimeProvider.System);
        await using var connections = new RemoteConnections(store, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null,
            feature, open: (profile, _) =>
            {
                if (profile.Ssh == "fresh-host")
                    throw new RemoteHostNotInstalledException($"SSH connected to {profile.Ssh}, but Assembly host isn't installed there yet.");
                var ex = new InvalidOperationException($"couldn't reach {profile.Ssh} over ssh (ssh exit 255)");
                ex.Data[RemoteTunnel.ReasonCodeKey] = RemoteTunnel.SshUnreachableReason;
                throw ex;
            });

        store.Import(new("fresh", "fresh-host"));
        store.Import(new("dead", "dead-host"));
        await connections.ConnectionAsync("fresh", true, CancellationToken.None);
        await connections.ConnectionAsync("dead", true, CancellationToken.None);

        var freshItem = status.Items.Single(item => item.Name == "fresh");
        Assert.False(freshItem.Reachable);
        Assert.Equal("host_not_installed", freshItem.ReasonCode);

        var deadItem = status.Items.Single(item => item.Name == "dead");
        Assert.False(deadItem.Reachable);
        Assert.Equal("ssh_unreachable", deadItem.ReasonCode);
    }

    private sealed class DisposalReceipt(TaskCompletionSource done) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { done.TrySetResult(); return ValueTask.CompletedTask; }
    }
}

using Assembly.Application.Common.Database;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Engine;
using System.Text.Json;
using System.Collections.Concurrent;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;

namespace Assembly.Infrastructure.Remote;

/// <summary>Owns each saved machine's connection, copied rows and helper delivery for this backend lifetime.</summary>
internal sealed partial class RemoteConnections : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly MachineStore _store;
    private readonly IAtomicWriter _writer;
    private readonly EngineRuntime? _acceptanceEngine;
    private readonly RemoteHistorySync? _historySync;
    private readonly MachineSet _machines;
    private readonly MachineStatus _status;
    private readonly LiveHub _hub;
    private readonly SessionStore _sessions;
    private readonly TextWriter _log;
    private readonly Action<string>? _turnEnded;
    private readonly Action<IWriteScope, string>? _mirrored;
    private readonly MachinesFeature _feature;
    private readonly Func<SavedMachine, CancellationToken, Task<(RemoteConfig Config, IAsyncDisposable? Tunnel)>> _open;
    private readonly global::Assembly.Infrastructure.Topics.Topics _topics;
    private readonly global::Assembly.Infrastructure.Topics.Topics.Subscription _subscription;
    private readonly Dictionary<string, Task> _pending = [];
    // Includes running work and every waiter, independently of the queue tail.
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _operations = [];
    private readonly ConcurrentDictionary<string, (RemoteMachine Machine, EngineMirror Mirror, IAsyncDisposable? Tunnel, MachineStatus Status, RemoteConfig Config, SavedMachine Profile)> _active = new();
    private sealed class CliRefresh
    {
        internal readonly CancellationTokenSource Stop = new();
        internal Task Work = Task.CompletedTask;
        internal bool Requested;
        internal bool Running;
    }
    private readonly Dictionary<string, CliRefresh> _cliRefresh = [];
    private bool _disposed;

    public RemoteConnections(MachineStore store, IAtomicWriter writer, MachineSet machines, MachineStatus status, LiveHub hub, SessionStore sessions,
        global::Assembly.Infrastructure.Topics.Topics topics, TextWriter log, MachinesFeature feature,
        Action<string>? turnEnded = null,
        Func<SavedMachine, CancellationToken, Task<(RemoteConfig Config, IAsyncDisposable? Tunnel)>>? open = null,
        Action<IWriteScope, string>? mirrored = null, EngineRuntime? acceptanceEngine = null,
        RemoteHistorySync? historySync = null)
    {
        (_store, _machines, _status, _hub, _sessions, _topics, _log, _feature, _turnEnded) =
            (store, machines, status, hub, sessions, topics, log, feature, turnEnded);
        _writer = writer;
        _acceptanceEngine = acceptanceEngine;
        _historySync = historySync;
        _mirrored = mirrored;
        _store.Status = status;
        _open = open ?? OpenAsync;
        // A private commit notice avoids counting this owner as a window watching machines (which keeps probes awake).
        // This callback only queues work: no SSH, database read or await under Topics' lock.
        _subscription = topics.Subscribe(MachineStore.Changes, null, _ => { }, (name, json) =>
        {
            if (name is null) return;
            var profile = JsonSerializer.Deserialize(json, SessionsJson.Default.SavedMachine);
            _machines.Remove(name);
            _ = Queue(name, profile is not null);
        });
    }

    public void Start(SavedMachine? import = null)
    {
        if (import is not null)
            // Explicit startup flags win each time, through the same committed profile notification as a socket save.
            _store.Import(import);
        foreach (var profile in _store.All(CancellationToken.None))
        {
            lock (_gate)
                if (_pending.ContainsKey(profile.Name)) continue;
            _ = Queue(profile.Name, true);
        }
    }

    public Task ConnectionAsync(string name, bool connect, CancellationToken cancel)
    {
        if (_store.Get(name, cancel) is null) throw new Assembly.Application.Common.Calls.CallFailed("unknown remote machine");
        return Queue(name, connect, probe: true, cancel).WaitAsync(cancel);
    }

    internal Task ReadyAsync(string name) { lock (_gate) return _pending[name]; }

    /// <summary>The connection already open at startup; subsequent connection changes remain owned here.</summary>
    internal (RemoteMachine Machine, RemoteConfig Config, Action Unreachable)? StartupSnapshot(string? name)
    {
        if (name is null || !_active.TryGetValue(name, out var active)) return null;
        return (active.Machine, active.Config, () => active.Status.Unreachable(name, "Board connection closed"));
    }

    internal RemoteMachine? ByName(string name) => _active.TryGetValue(name, out var active) ? active.Machine : null;

    internal IReadOnlyList<(string Name, RemoteMachine Machine)> ActiveMachines() =>
        [.. _active.Select(entry => (entry.Key, entry.Value.Machine))];

    internal Task<bool> WaitForMirroredSessionAsync(
        IAppDatabase db,
        string remoteName,
        string sessionId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (HasLiveMirroredSession(db, remoteName, sessionId, ct))
            return Task.FromResult(true);
        if (!_active.TryGetValue(remoteName, out var active))
            return Task.FromResult(false);
        var mirror = active.Mirror;
        return WaitForMirroredSessionCoreAsync(
            () => HasLiveMirroredSession(db, remoteName, sessionId, ct),
            handler =>
            {
                mirror.Applied += handler;
                mirror.CaughtUp += handler;
            },
            handler =>
            {
                mirror.Applied -= handler;
                mirror.CaughtUp -= handler;
            },
            mirror.Stopping,
            timeout,
            ct);
    }

    internal static bool HasLiveMirroredSession(IAppDatabase db, string remoteName, string sessionId, CancellationToken ct) =>
        db.QueryFirst("""
            SELECT COUNT(*) FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation
            WHERE m.name=$name AND m.state='live'
              AND r.entity_kind='session' AND r.entity_id=$id
            """, row => row.Long(0), ct, new SqlArg("$name", remoteName), new("$id", sessionId)) > 0;

    internal static async Task<bool> WaitForMirroredSessionCoreAsync(
        Func<bool> checkPresent,
        Action<Action> subscribe,
        Action<Action> unsubscribe,
        CancellationToken mirrorStopping,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (checkPresent()) return true;

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            try
            {
                if (checkPresent())
                    ready.TrySetResult(true);
            }
            catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
            {
                ready.TrySetResult(false);
            }
        }

        using var timer = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token, mirrorStopping);
        subscribe(Check);
        try
        {
            // Re-check immediately after subscribing so a commit racing subscribe cannot lose the wakeup.
            Check();
            if (ready.Task.IsCompleted) return await ready.Task.ConfigureAwait(false);

            await using var reg = linked.Token.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
                ready);
            var found = await ready.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return found;
        }
        finally
        {
            unsubscribe(Check);
        }
    }

    internal RemoteHistorySync? HistorySync => _historySync;
    internal Action<string>? RemoteCaughtUp { get; set; }

    internal RemoteMachine? ByEngineMachine(IAppDatabase db, string machine)
    {
        var name = db.QueryFirst("SELECT name FROM engine_mirror WHERE machine=$machine AND state<>'retired'",
            row => row.Text(0), CancellationToken.None, new SqlArg("$machine", machine))
            ?? throw new KeyNotFoundException("Unknown remote engine machine");
        return _active.TryGetValue(name, out var active) ? active.Machine
            : throw Disconnected(name);
    }

    internal static MachineUnreachable Disconnected(string name) => new(name, $"{name}: machine socket is disconnected");

    internal RemoteCliProfile? CliLocator(IAppDatabase db, string machine, CancellationToken ct)
    {
        var name = db.QueryFirst("SELECT name FROM engine_mirror WHERE machine=$machine AND state<>'retired'",
            row => row.Text(0), ct, new SqlArg("$machine", machine));
        if (name is null) return null;
        var saved = _store.GetCliLocator(name, ct);
        return saved?.Locator.MachineId == machine ? saved : null;
    }

    internal void RefreshCliLocator(string name)
    {
        if (!_active.TryGetValue(name, out var active)) return;
        CliRefresh? cli;
        lock (_gate) _cliRefresh.TryGetValue(name, out cli);
        if (cli is null) return;
        var snapshot = _store.CaptureProfile(name, CancellationToken.None);
        if (snapshot is not null)
            RequestCliLocator(name, active.Machine, active.Mirror, snapshot, cli);
    }

    private void RequestCliLocator(string name, RemoteMachine remote, EngineMirror mirror, MachineProfileSnapshot profile, CliRefresh refresh)
    {
        lock (_gate)
        {
            if (_disposed || refresh.Stop.IsCancellationRequested) return;
            refresh.Requested = true;
            if (refresh.Running) return;
            refresh.Running = true;
            refresh.Work = Task.Run(async () =>
            {
                while (true)
                {
                    lock (_gate)
                    {
                        if (!refresh.Requested || refresh.Stop.IsCancellationRequested)
                        { refresh.Running = false; return; }
                        refresh.Requested = false;
                    }
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                        using var stop = CancellationTokenSource.CreateLinkedTokenSource(refresh.Stop.Token, deadline.Token);
                        var live = await mirror.CaptureLiveBindingAsync(stop.Token);
                        if (live is null) continue;
                        using var ownerStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, live.Invalidated);
                        var locator = await remote.ReadCliLocatorAsync(live.OwnerBinding, ownerStop.Token);
                        if (!await mirror.IsCurrentLiveBindingAsync(live, ownerStop.Token)) continue;
                        _writer.Write("machines.cli-locator", scope =>
                        {
                            ownerStop.Token.ThrowIfCancellationRequested();
                            return !live.IsInvalidated && _active.TryGetValue(name, out var active) && ReferenceEquals(active.Machine, remote)
                                && _store.SetCliLocator(scope, profile, locator);
                        });
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception) { _log.WriteLine($"{name}: CLI locator unavailable"); }
                }
            });
        }
    }

    internal IReadOnlyList<(RemoteMachine Machine, EngineMirror Mirror)> CaptureMirrorOwners() =>
        _active.Values.Select(active => (active.Machine, active.Mirror)).ToArray();

    internal async Task<(RemoteMachine Machine, EngineMirror.LiveMirrorBinding Live, Action EnsureCurrent)>
        CaptureSessionOpenSourceAsync(IAppDatabase db, ExpectedSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Generation <= 0 || source.RouteMachine is not { Length: > 0 } name || db.QueryFirst("""
                SELECT COUNT(*) FROM engine_mirror WHERE machine=$machine AND name=$name
                    AND generation=$generation AND state='live'
                """, row => row.Long(0), ct, new SqlArg("$machine", source.Machine), new("$name", name),
                new("$generation", source.Generation)) != 1 || !_active.TryGetValue(name, out var captured))
            throw new CallFailed("The selected row source changed.", "source_changed");
        var live = await captured.Mirror.CaptureLiveBindingAsync(ct);
        if (live is null || live.Machine != source.Machine || live.Generation != source.Generation)
            throw new CallFailed("The selected row source changed.", "source_changed");
        void EnsureCurrent()
        {
            if (live.IsInvalidated || !_active.TryGetValue(name, out var current) ||
                !ReferenceEquals(current.Machine, captured.Machine) || !ReferenceEquals(current.Mirror, captured.Mirror) ||
                !ReferenceEquals(_machines.Named(name), captured.Machine))
                throw new CallFailed("The selected row source changed.", "source_changed");
        }
        EnsureCurrent();
        return (captured.Machine, live, EnsureCurrent);
    }

    /// <summary>
    /// Opening a remote session this desktop has no proven facade for records it from the captured live mirror, with its
    /// helper cards, in one write, while the mirror stays current. Opening it again writes nothing.
    /// </summary>
    internal void RecordOpenedFacade(SessionStore sessions, RemoteMachine machine, EngineMirror.LiveMirrorBinding live,
        Action ensureCurrent, string sessionId, CancellationToken cancellation)
    {
        if (sessions.Recorded(sessionId, live.Machine, machine.Name!, cancellation)) return;
        _writer.Write("sessions.opened", scope =>
        {
            ensureCurrent();
            if (machine.RecordMirroredFacade(scope, live.Machine, sessionId)) _mirrored?.Invoke(scope, live.Machine);
            return 0;
        });
    }

    /// <summary>
    /// A first use other than an open (moving it from the rail) records the facade of a session only a live mirror
    /// carries, as its open does. Nothing is written when no live mirror carries it or its owner can't be proven.
    /// </summary>
    internal async Task RecordFirstUseAsync(IAppDatabase db, SessionStore sessions, string sessionId, CancellationToken ct)
    {
        if (sessions.Get(sessionId) is not null) return;
        var expected = db.QueryFirst("""
            SELECT m.machine,m.generation,m.name FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation AND m.state='live'
            WHERE r.entity_kind='session' AND r.entity_id=$id
            """, row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), ct, new SqlArg("$id", sessionId));
        if (expected is null) return;
        var captured = await CaptureSessionOpenSourceAsync(db, expected, ct);
        RecordOpenedFacade(sessions, captured.Machine, captured.Live, captured.EnsureCurrent, sessionId, ct);
    }

    private Task Queue(string name, bool connect, bool probe = false, CancellationToken cancel = default)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            var previous = _pending.GetValueOrDefault(name);
            if (!_operations.TryGetValue(name, out var operations)) _operations[name] = operations = [];
            if (!connect || !probe)
                foreach (var operation in operations) operation.Cancel();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            operations.Add(stop);
            var work = Task.Run(async () =>
            {
                try
                {
                    if (previous is not null)
                        try { await previous; }
                        catch (Exception error) { _log.WriteLine($"{name} previous connection: {error.Message}"); }
                    if (stop.IsCancellationRequested) return;
                    if (connect && probe && _active.TryGetValue(name, out var active))
                    {
                        if (active.Tunnel is RemoteTunnel activeTunnel) activeTunnel.TryNow();
                        try { await _feature.ConnectAsync(active.Machine, stop.Token); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                        return;
                    }
                    var followed = _active.TryGetValue(name, out var prior) ? prior.Machine.FollowedSessions : [];
                    await CleanupAsync(name);
                    var capturedProfile = _store.CaptureProfile(name, stop.Token);
                    var profile = capturedProfile?.Profile;
                    if (profile is null)
                    {
                        _writer.Write("machines.retire_mirror", scope =>
                        {
                            Assembly.Engine.Mirror.MirrorApply.RetireByName(scope, name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                            return 0;
                        });
                        _topics.Publish(SessionsFeature.RailTopic, "mirror:" + name,
                            JsonSerializer.Serialize(new SessionsFeature.RailChange("mirror:" + name), SessionsJson.Default.RailChange));
                        _status.Remove(name);
                        return;
                    }
                    _status.Profile(profile);
                    var scoped = _status.Scope(name);
                    if (!connect) { scoped.Unreachable(name, "disconnected"); return; }
                    if (stop.IsCancellationRequested) return;
                    IAsyncDisposable? tunnel = null;
                    try
                    {
                        var opened = await _open(profile, stop.Token);
                        tunnel = opened.Tunnel;
                        stop.Token.ThrowIfCancellationRequested();
                        if (tunnel is RemoteTunnel ssh) ssh.Exited += () => scoped.Unreachable(name, "ssh tunnel exited");
                        var remote = new RemoteMachine(name, opened.Config.Address, opened.Config.Token, _hub, _sessions, _log, scoped, _turnEnded, _topics,
                            connectionIdentity: $"{profile.Ssh.Length}:{profile.Ssh}{profile.Port}:{profile.TokenFile.Length}:{profile.TokenFile}", acceptanceEngine: _acceptanceEngine);
                        if (tunnel is RemoteTunnel returning) returning.Forwarding += remote.ConnectNow;
                        var mirror = new EngineMirror(remote, _writer, TimeProvider.System, _log, _mirrored);
                        var cli = new CliRefresh();
                        lock (_gate) _cliRefresh[name] = cli;
                        mirror.CaughtUp += () =>
                        {
                            RequestCliLocator(name, remote, mirror, capturedProfile!, cli);
                            RemoteCaughtUp?.Invoke(name);
                            MachineReady?.Invoke(name);
                        };
                        _active[name] = (remote, mirror, tunnel, scoped, opened.Config with { Name = name }, profile);
                        tunnel = null;
                        _machines.Set(remote);
                        remote.WatchRunning(followed.Concat(_store.RunningTurns(name)), _store.RunningHelpers(name));
                        if (probe) await _feature.ConnectAsync(remote, stop.Token);
                        else
                            try { await remote.ProbeAsync(stop.Token); }
                            catch (MachineUnreachable) { }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        var reasonCode = error is RemoteHostNotInstalledException
                            ? RemoteTunnel.HostNotInstalledReason
                            : error.Data[RemoteTunnel.ReasonCodeKey] as string;
                        scoped.Unreachable(name, error.Message, reasonCode);
                    }
                    finally { if (tunnel is not null) await tunnel.DisposeAsync(); }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    lock (_gate)
                    {
                        operations.Remove(stop);
                        stop.Dispose();
                    }
                }
            }, CancellationToken.None); // Cleanup must run even if the queued operation was cancelled.
            _pending[name] = work;
            return work;
        }
    }

    private async Task<(RemoteConfig, IAsyncDisposable?)> OpenAsync(SavedMachine profile, CancellationToken cancel)
    {
        var opened = await RemoteTunnel.ConnectAsync(profile.Ssh, profile.Port, profile.TokenFile, _log, cancel);
        // The config name is the SSH destination; sessions use the saved stable name instead.
        return (opened.Config, opened.Tunnel);
    }

    private async Task CleanupAsync(string name)
    {
        MachineDisconnected?.Invoke(name);
        _historySync?.PauseMachine(name);
        try { await _feature.StopProbesAsync(name); }
        finally
        {
            if (_active.TryRemove(name, out var old))
            {
                old.Status.Stop();
                CliRefresh? cli;
                lock (_gate) _cliRefresh.Remove(name, out cli);
                if (cli is not null)
                {
                    await cli.Stop.CancelAsync();
                    try { await cli.Work; }
                    finally { cli.Stop.Dispose(); }
                }
                try { await old.Mirror.DisposeAsync(); }
                finally
                {
                    try { await old.Machine.DisposeAsync(); }
                    finally { if (old.Tunnel is not null) await old.Tunnel.DisposeAsync(); }
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _topics.Unsubscribe(_subscription);
        Task[] tasks;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var operations in _operations.Values)
                foreach (var operation in operations) operation.Cancel();
            tasks = [.. _pending.Values];
        }
        List<Exception> errors = [];
        try { await Task.WhenAll(tasks); }
        catch (Exception error) { errors.Add(error); }
        foreach (var name in _active.Keys)
            try { await CleanupAsync(name); }
            catch (Exception error) { errors.Add(error); }
        if (_historySync is not null)
            try { await _historySync.DisposeAsync(); }
            catch (Exception error) { errors.Add(error); }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
}

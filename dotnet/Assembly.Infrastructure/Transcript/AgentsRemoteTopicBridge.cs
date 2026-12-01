using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

/// <summary>
/// On-demand remote topic bridge for <c>agents-childTranscript</c> and <c>agents-subagents</c>.
/// Subscriptions use machine-scoped keys (<c>&lt;machine&gt;::&lt;id&gt;</c>), perform zero work while idle,
/// emit one post-attach sync invalidation after the remote subscription becomes active so commits during the
/// connect window are never missed, reattach automatically on remote reconnect while local subscribers remain,
/// and cancel immediately when the last local subscriber leaves or on dispose.
/// </summary>
internal sealed class AgentsRemoteTopicBridge : IDisposable
{
    private const string KeySeparator = "::";

    private sealed class DesiredTarget(string remoteMachine, string remoteKey)
    {
        internal string RemoteMachine { get; } = remoteMachine;
        internal string RemoteKey { get; } = remoteKey;
        internal string? ResolvedRoute { get; set; }
        internal bool ProtocolRefused { get; set; }
        internal long LastReconnectEpoch { get; set; }
    }

    private sealed class StreamEntry(CancellationTokenSource stop, long startEpoch)
    {
        internal CancellationTokenSource Stop { get; } = stop;
        internal long StartEpoch { get; } = startEpoch;
        internal Task Run { get; set; } = Task.CompletedTask;
    }

    private readonly IAppDatabase _db;
    private readonly ITopics _topics;
    private readonly RemoteConnections? _connections;
    private readonly Func<string, string, string, CancellationToken, IAsyncEnumerable<JsonElement>>? _openRemoteTopic;
    private readonly Topics.Topics.Subscription? _mirrored;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Topic, string LocalKey), DesiredTarget> _desired = [];
    private readonly Dictionary<(string Topic, string LocalKey), StreamEntry> _entries = [];
    private readonly Dictionary<RemoteMachine, Action> _observedMachines = [];
    private readonly Dictionary<EngineMirror, Action> _observedMirrors = [];
    private readonly List<Task> _draining = [];
    private int _desiredCount;
    private long _reconnectEpoch;
    private bool _disposed;

    internal AgentsRemoteTopicBridge(
        IAppDatabase db,
        ITopics topics,
        RemoteConnections? connections,
        Func<string, string, string, CancellationToken, IAsyncEnumerable<JsonElement>>? openRemoteTopic = null)
    {
        _db = db;
        _topics = topics;
        _connections = connections;
        _openRemoteTopic = openRemoteTopic;
        if (topics is Topics.Topics concreteTopics)
        {
            // Listen to the internal mirror commit notice (not the public machines topic) so idle bridges
            // never keep remote probes awake, while reconnecting remotes still wake dropped streams.
            _mirrored = concreteTopics.Subscribe(
                "__engine_mirrored",
                null,
                _ => { },
                (mirroredMachine, _) => ReattachDisconnected(isSocketOpen: false, routeFilter: null, mirroredMachine: mirroredMachine));
        }
    }

    internal static bool TryParseRemoteKey(string? localKey, out string remoteMachine, out string remoteKey)
    {
        remoteMachine = string.Empty;
        remoteKey = string.Empty;
        if (string.IsNullOrWhiteSpace(localKey)) return false;
        var sep = localKey.IndexOf(KeySeparator, StringComparison.Ordinal);
        if (sep <= 0 || sep + KeySeparator.Length >= localKey.Length) return false;
        remoteMachine = localKey[..sep].Trim();
        remoteKey = localKey[(sep + KeySeparator.Length)..].Trim();
        return remoteMachine.Length > 0 && remoteKey.Length > 0;
    }

    /// <summary>Starts forwarding a remote keyed topic when <paramref name="localKey"/> is machine-scoped.</summary>
    internal void TryEnsureSubscribed(string topic, string? localKey)
    {
        if (_connections is null && _openRemoteTopic is null) return;
        if (!TryParseRemoteKey(localKey, out var remoteMachine, out var remoteKey)) return;

        var mapKey = (topic, localKey!);
        lock (_gate)
        {
            if (_disposed) return;
            PruneDrainingLocked();
            if (!_desired.TryGetValue(mapKey, out var target))
            {
                target = new DesiredTarget(remoteMachine, remoteKey);
                _desired[mapKey] = target;
                Volatile.Write(ref _desiredCount, _desired.Count);
            }
            else
            {
                target.ProtocolRefused = false;
            }

            SyncObserversLocked();
            if (!_entries.ContainsKey(mapKey))
                StartLocked(topic, localKey!, target);
        }
    }

    /// <summary>Reattaches any desired remote topic streams that dropped during a transient disconnect.</summary>
    internal void ReattachDisconnected(bool isSocketOpen = false, string? routeFilter = null, string? mirroredMachine = null)
    {
        if (Volatile.Read(ref _desiredCount) == 0) return;

        lock (_gate)
        {
            if (_disposed || _desired.Count == 0) return;
            _reconnectEpoch++;
            var addedRoutes = SyncObserversLocked();
            PruneDrainingLocked();

            foreach (var (mapKey, target) in _desired)
            {
                if (!MatchesReconnect(target, routeFilter, addedRoutes, mirroredMachine)) continue;
                if (isSocketOpen || addedRoutes is not null) target.ProtocolRefused = false;
                if (target.ProtocolRefused) continue;

                target.LastReconnectEpoch = _reconnectEpoch;
                if (!_entries.ContainsKey(mapKey))
                    StartLocked(mapKey.Topic, mapKey.LocalKey, target);
            }
        }
    }

    internal void Stop(string topic, string? localKey)
    {
        List<StreamEntry> toCancel = [];
        lock (_gate)
        {
            PruneDrainingLocked();
            if (localKey is not null)
            {
                var mapKey = (topic, localKey);
                _desired.Remove(mapKey);
                if (_entries.Remove(mapKey, out var entry))
                {
                    toCancel.Add(entry);
                    _draining.Add(entry.Run);
                }
            }
            else
            {
                foreach (var k in _desired.Keys.Where(k => k.Topic == topic).ToList())
                    _desired.Remove(k);
                foreach (var k in _entries.Keys.Where(k => k.Topic == topic).ToList())
                {
                    if (_entries.Remove(k, out var entry))
                    {
                        toCancel.Add(entry);
                        _draining.Add(entry.Run);
                    }
                }
            }

            Volatile.Write(ref _desiredCount, _desired.Count);
            if (_desired.Count == 0)
                DetachAllObserversLocked();
        }

        foreach (var entry in toCancel)
        {
            try { entry.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        _mirrored?.Dispose();
        List<StreamEntry> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _entries.Values];
            _desired.Clear();
            _entries.Clear();
            _draining.Clear();
            Volatile.Write(ref _desiredCount, 0);
            DetachAllObserversLocked();
        }
        foreach (var entry in all)
        {
            try { entry.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void StartLocked(string topic, string localKey, DesiredTarget target)
    {
        var stop = new CancellationTokenSource();
        var entry = new StreamEntry(stop, _reconnectEpoch);
        _entries[(topic, localKey)] = entry;
        entry.Run = ForwardAsync(topic, localKey, target, entry);
    }

    private bool MatchesReconnect(
        DesiredTarget target, string? routeFilter, HashSet<string>? addedRoutes, string? mirroredMachine)
    {
        if (_connections is null) return true;

        if (routeFilter is not null)
        {
            return target.ResolvedRoute is null
                || string.Equals(target.ResolvedRoute, routeFilter, StringComparison.Ordinal)
                || string.Equals(target.RemoteMachine, routeFilter, StringComparison.Ordinal);
        }

        if (addedRoutes is not null &&
            (target.ResolvedRoute is null
                || addedRoutes.Contains(target.ResolvedRoute)
                || addedRoutes.Contains(target.RemoteMachine)))
        {
            return true;
        }

        return mirroredMachine is not null && string.Equals(target.RemoteMachine, mirroredMachine, StringComparison.Ordinal);
    }

    private HashSet<string>? SyncObserversLocked()
    {
        if (_connections is null) return null;
        if (_desired.Count == 0)
        {
            DetachAllObserversLocked();
            return null;
        }

        var owners = _connections.CaptureMirrorOwners();
        var activeMachines = new HashSet<RemoteMachine>();
        var activeMirrors = new HashSet<EngineMirror>();
        HashSet<string>? addedRoutes = null;

        foreach (var (machine, mirror) in owners)
        {
            activeMachines.Add(machine);
            activeMirrors.Add(mirror);
            var routeName = machine.Name;

            if (!_observedMachines.ContainsKey(machine))
            {
                Action onOpened = () => ReattachDisconnected(isSocketOpen: true, routeFilter: routeName);
                _observedMachines[machine] = onOpened;
                machine.SocketOpened += onOpened;
                if (!string.IsNullOrEmpty(routeName))
                    (addedRoutes ??= new(StringComparer.Ordinal)).Add(routeName);
            }

            if (!_observedMirrors.ContainsKey(mirror))
            {
                Action onCaughtUp = () => ReattachDisconnected(isSocketOpen: true, routeFilter: routeName);
                _observedMirrors[mirror] = onCaughtUp;
                mirror.CaughtUp += onCaughtUp;
                if (!string.IsNullOrEmpty(routeName))
                    (addedRoutes ??= new(StringComparer.Ordinal)).Add(routeName);
            }
        }

        foreach (var machine in _observedMachines.Keys.Where(m => !activeMachines.Contains(m)).ToArray())
        {
            machine.SocketOpened -= _observedMachines[machine];
            _observedMachines.Remove(machine);
        }

        foreach (var mirror in _observedMirrors.Keys.Where(m => !activeMirrors.Contains(m)).ToArray())
        {
            mirror.CaughtUp -= _observedMirrors[mirror];
            _observedMirrors.Remove(mirror);
        }

        return addedRoutes;
    }

    private void DetachAllObserversLocked()
    {
        foreach (var (machine, handler) in _observedMachines)
            machine.SocketOpened -= handler;
        _observedMachines.Clear();

        foreach (var (mirror, handler) in _observedMirrors)
            mirror.CaughtUp -= handler;
        _observedMirrors.Clear();
    }

    private async Task ForwardAsync(
        string topic, string localKey, DesiredTarget target, StreamEntry entry)
    {
        // Yield immediately so no SQLite, Topics lock, or network I/O ever runs synchronously inside callbacks.
        await Task.Yield();
        var ct = entry.Stop.Token;
        var protocolRefused = false;
        var noSubscribers = false;
        try
        {
            if (ct.IsCancellationRequested)
                return;
            if (!_topics.HasSubscribers(topic, localKey))
            {
                noSubscribers = true;
                return;
            }

            var frames = _openRemoteTopic is not null
                ? _openRemoteTopic(target.RemoteMachine, topic, target.RemoteKey, ct)
                : OpenViaConnectionsAsync(target, topic, ct);

            await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            {
                if (frame.ValueKind != JsonValueKind.Object) continue;
                var type = frame.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : null;
                if (type == "state")
                {
                    PublishSyncInvalidation(topic, localKey, target.RemoteKey);
                }
                else if (type == "change" && frame.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
                {
                    _topics.Publish(topic, localKey, item.GetRawText());
                }
                else if (type == "error")
                {
                    protocolRefused = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CallFailed or MachineUnreachable or IOException or WebSocketException or ObjectDisposedException or KeyNotFoundException)
        {
            // Disconnected or incompatible remote: exit quietly and wait for a reconnect event.
        }
        finally
        {
            lock (_gate)
            {
                if (protocolRefused) target.ProtocolRefused = true;
                if (_entries.TryGetValue((topic, localKey), out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove((topic, localKey));
                    if (!_disposed && !ct.IsCancellationRequested && !noSubscribers && !target.ProtocolRefused
                        && _desired.TryGetValue((topic, localKey), out var desired) && ReferenceEquals(desired, target)
                        && target.LastReconnectEpoch > entry.StartEpoch)
                    {
                        StartLocked(topic, localKey, target);
                    }
                }
            }
            entry.Stop.Dispose();
        }
    }

    private async IAsyncEnumerable<JsonElement> OpenViaConnectionsAsync(
        DesiredTarget target, string topic, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_connections is null) yield break;
        var routeName = ResolveRouteName(target.RemoteMachine, ct);
        if (string.IsNullOrWhiteSpace(routeName)) yield break;
        lock (_gate) target.ResolvedRoute = routeName;

        var owner = await _connections.CaptureProjectOwnerAsync(routeName, ct).ConfigureAwait(false);
        await foreach (var frame in owner.Machine.TopicFramesAsync(topic, owner.Binding, ct, key: target.RemoteKey).ConfigureAwait(false))
            yield return frame;
    }

    private string? ResolveRouteName(string machineOrRoute, CancellationToken ct)
    {
        if (_connections?.ByName(machineOrRoute) is not null)
            return machineOrRoute;
        return _db.QueryFirst(
            "SELECT name FROM engine_mirror WHERE machine=$m AND state<>'retired' LIMIT 1",
            r => r.Text(0),
            ct,
            new SqlArg("$m", machineOrRoute));
    }

    private void PublishSyncInvalidation(string topic, string localKey, string remoteKey)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (topic == AgentsTranscriptFeature.ChildTranscriptTopic)
        {
            var json = JsonSerializer.Serialize(
                new ChildTranscriptUpdate(remoteKey, 0, now),
                AgentsTranscriptJson.Default.ChildTranscriptUpdate);
            _topics.Publish(topic, localKey, json);
        }
        else if (topic == AgentsTranscriptFeature.SubagentsTopic)
        {
            var json = JsonSerializer.Serialize(
                new SessionSubagentsUpdate(remoteKey, 0, now),
                AgentsTranscriptJson.Default.SessionSubagentsUpdate);
            _topics.Publish(topic, localKey, json);
        }
    }

    private void PruneDrainingLocked()
    {
        _draining.RemoveAll(t => t.IsCompleted);
    }
}

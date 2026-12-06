using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.AgentCwd;

namespace Assembly.Infrastructure.Chat.AgentCwd;

/// <summary>
/// Supervised, reconnecting bridge mirroring remote <c>agentCwd</c> topics into Desktop's <see cref="ITopics"/>.
/// Clears stale remote entries immediately on disconnect, resubscribes automatically on reconnect via mirror/machine
/// notifications, and stops cleanly when no local subscribers remain or on <see cref="DisposeAsync"/>.
/// </summary>
internal sealed class AgentCwdRemoteBridge : IAgentCwdRemoteSource, IAsyncDisposable
{
    private sealed record Supervisor(CancellationTokenSource Stop, Channel<bool> Wakeup, Task Run);

    private readonly ITopics _topics;
    private readonly Topics.Topics? _concreteTopics;
    private readonly Func<CancellationToken, IReadOnlyList<string>> _listLiveMachines;
    private readonly Func<string, CancellationToken, IAsyncEnumerable<JsonElement>> _openRemoteTopic;
    private readonly TimeProvider _time;
    private readonly TextWriter _log;

    private readonly Lock _gate = new();
    private Supervisor? _supervisor;
    private readonly HashSet<string> _knownMachines = new(StringComparer.Ordinal);
    private readonly List<(CancellationTokenSource Stop, Task Run)> _draining = [];
    private readonly Dictionary<string, (string Machine, AgentCwdChange Change)> _remoteBySession = new(StringComparer.Ordinal);
    private readonly Topics.Topics.Subscription? _mirroredSub;
    private readonly Topics.Topics.Subscription? _machinesSub;
    private bool _disposed;

    internal AgentCwdRemoteBridge(
        ITopics topics,
        Func<CancellationToken, IReadOnlyList<string>> listLiveMachines,
        Func<string, CancellationToken, IAsyncEnumerable<JsonElement>> openRemoteTopic,
        TimeProvider time,
        TextWriter? log = null)
    {
        _topics = topics;
        _concreteTopics = topics as Topics.Topics;
        _listLiveMachines = listLiveMachines;
        _openRemoteTopic = openRemoteTopic;
        _time = time;
        _log = log ?? TextWriter.Null;
        _topics.Unsubscribed += OnUnsubscribed;
        if (_concreteTopics is not null)
        {
            _mirroredSub = _concreteTopics.Subscribe("__engine_mirrored", null, _ => { }, (_, _) => Wake());
            _machinesSub = _concreteTopics.Subscribe("machines", null, _ => { }, (_, _) => Wake());
        }
    }

    public IReadOnlyList<AgentCwdChange> SnapshotAll()
    {
        lock (_gate)
            return _remoteBySession.Values.Select(entry => entry.Change).ToArray();
    }

    public void EnsureSubscribed()
    {
        lock (_gate)
        {
            if (_disposed || _supervisor is not null) return;
            PruneDrainingLocked();
            var stop = new CancellationTokenSource();
            var wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
            var run = RunSupervisorAsync(wakeup, stop.Token);
            _supervisor = new Supervisor(stop, wakeup, run);
        }
    }

    internal void NotifyMachine(string? machineName = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!string.IsNullOrWhiteSpace(machineName))
                _knownMachines.Add(machineName);
            _supervisor?.Wakeup.Writer.TryWrite(true);
        }
    }

    private void Wake()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _supervisor?.Wakeup.Writer.TryWrite(true);
        }
    }

    private void OnUnsubscribed(string topic, string? key)
    {
        if (topic != AgentCwdFeature.Topic) return;
        if (_concreteTopics is not null)
        {
            if (_concreteTopics.HasSubscribers(topic)) return;
        }
        else if (key is not null)
        {
            return;
        }

        Supervisor? removed;
        lock (_gate)
        {
            if (_supervisor is null) return;
            removed = _supervisor;
            _supervisor = null;
            PruneDrainingLocked();
            _draining.Add((removed.Stop, removed.Run));
        }
        removed.Wakeup.Writer.TryComplete();
        try { removed.Stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task RunSupervisorAsync(Channel<bool> wakeup, CancellationToken ct)
    {
        await Task.Yield();
        var active = new Dictionary<string, Task>(StringComparer.Ordinal);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReapCompleted(active);
                foreach (var machine in CollectTargetMachines(ct))
                {
                    if (string.IsNullOrWhiteSpace(machine) || active.ContainsKey(machine)) continue;
                    active[machine] = RunMachineTopicAsync(machine, ct);
                }

                if (!await wakeup.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                while (wakeup.Reader.TryRead(out _)) { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (active.Count > 0)
            {
                try { await Task.WhenAll(active.Values).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private async Task RunMachineTopicAsync(string machine, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _openRemoteTopic(machine, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (!frame.TryGetProperty("t", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    continue;
                var frameType = typeEl.GetString();
                if (frameType == "state" && frame.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    ApplyStateSnapshot(machine, items);
                }
                else if (frameType == "change" && frame.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
                {
                    ApplyForwardedItem(machine, item);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CallFailed or MachineUnreachable or IOException or WebSocketException or ObjectDisposedException or JsonException)
        {
            _log.WriteLine($"agentCwd: remote topic bridge ({machine}) stopped: {error.Message}");
        }
        finally
        {
            // Clear stale remote entries whenever the remote stream drops or disconnects.
            ClearMachineEntries(machine);
        }
    }

    private void ApplyStateSnapshot(string machine, JsonElement items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var toPublish = new List<AgentCwdChange>();
        foreach (var entry in items.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object)
                continue;
            var dto = itemEl.Deserialize(AgentCwdJson.Default.AgentCwdChange);
            if (dto is null || string.IsNullOrWhiteSpace(dto.SessionId)) continue;
            var tagged = dto with { Machine = machine };
            seen.Add(tagged.SessionId);
            if (tagged.ObservedFolder is not null)
                toPublish.Add(tagged);
        }

        var stale = new List<AgentCwdChange>();
        lock (_gate)
        {
            foreach (var kv in _remoteBySession.Where(kv => kv.Value.Machine == machine && !seen.Contains(kv.Key)).ToArray())
            {
                _remoteBySession.Remove(kv.Key);
                stale.Add(ClearedOf(kv.Value.Change));
            }
            foreach (var item in toPublish)
                _remoteBySession[item.SessionId] = (machine, item);
        }

        foreach (var item in stale) Publish(item);
        foreach (var item in toPublish) Publish(item);
    }

    private void ApplyForwardedItem(string machine, JsonElement item)
    {
        var dto = item.Deserialize(AgentCwdJson.Default.AgentCwdChange);
        if (dto is null || string.IsNullOrWhiteSpace(dto.SessionId)) return;
        var tagged = dto with { Machine = machine };
        lock (_gate)
        {
            if (tagged.ObservedFolder is null)
                _remoteBySession.Remove(tagged.SessionId);
            else
                _remoteBySession[tagged.SessionId] = (machine, tagged);
        }
        Publish(tagged);
    }

    private void ClearMachineEntries(string machine)
    {
        List<AgentCwdChange> cleared = [];
        lock (_gate)
        {
            foreach (var kv in _remoteBySession.Where(kv => kv.Value.Machine == machine).ToArray())
            {
                _remoteBySession.Remove(kv.Key);
                cleared.Add(ClearedOf(kv.Value.Change));
            }
        }
        foreach (var item in cleared) Publish(item);
    }

    private AgentCwdChange ClearedOf(AgentCwdChange prior) =>
        prior with
        {
            ObservedFolder = null,
            ObservedBranch = null,
            ObservedRepoRoot = null,
            IsWorktree = false,
            ObservedAt = _time.GetUtcNow(),
        };

    private void Publish(AgentCwdChange item) =>
        _topics.Publish(AgentCwdFeature.Topic, item.SessionId,
            JsonSerializer.Serialize(item, AgentCwdJson.Default.AgentCwdChange));

    private HashSet<string> CollectTargetMachines(CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
            foreach (var known in _knownMachines) names.Add(known);
        try
        {
            foreach (var live in _listLiveMachines(ct))
                if (!string.IsNullOrWhiteSpace(live)) names.Add(live);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log.WriteLine($"agentCwd: failed to list live remote machines: {error.Message}");
        }
        return names;
    }

    private static void ReapCompleted(Dictionary<string, Task> active)
    {
        foreach (var kv in active.Where(kv => kv.Value.IsCompleted).ToArray())
            active.Remove(kv.Key);
    }

    private void PruneDrainingLocked()
    {
        for (var i = _draining.Count - 1; i >= 0; i--)
        {
            if (_draining[i].Run.IsCompleted)
            {
                _draining[i].Stop.Dispose();
                _draining.RemoveAt(i);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Supervisor? supervisor;
        (CancellationTokenSource Stop, Task Run)[] draining;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            supervisor = _supervisor;
            _supervisor = null;
            draining = [.. _draining];
            _draining.Clear();
            _remoteBySession.Clear();
        }
        _topics.Unsubscribed -= OnUnsubscribed;
        _mirroredSub?.Dispose();
        _machinesSub?.Dispose();

        if (supervisor is not null)
        {
            supervisor.Wakeup.Writer.TryComplete();
            try { supervisor.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var tasks = draining.Select(d => d.Run).Concat(supervisor is null ? [] : [supervisor.Run]).ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        supervisor?.Stop.Dispose();
        foreach (var item in draining) item.Stop.Dispose();
    }
}

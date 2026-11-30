using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>
/// Bridges remote <see cref="LspRuntime.LspStatusTopic"/> and <see cref="LspRuntime.DiagnosticsTopic"/>
/// subscriptions from live remote machines into the local desktop <see cref="ITopics"/> under
/// machine-scoped keys while local subscribers are attached, unsubscribing cleanly when the last
/// local subscriber leaves or on <see cref="DisposeAsync"/>.
/// </summary>
internal sealed class SourceIntelligenceRemoteBridge : IAsyncDisposable
{
    private sealed record TopicSupervisor(CancellationTokenSource Stop, Channel<bool> Wakeup, Task Run);

    private readonly ITopics _topics;
    private readonly Func<CancellationToken, IReadOnlyList<string>> _listLiveMachines;
    private readonly Func<string, string, CancellationToken, IAsyncEnumerable<JsonElement>> _openRemoteTopic;
    private readonly TextWriter _log;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TopicSupervisor> _supervisors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownMachines = new(StringComparer.Ordinal);
    private readonly List<(CancellationTokenSource Stop, Task Run)> _draining = [];
    private readonly Dictionary<string, SourceLspStatusChangeDto> _remoteStatuses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceDiagnosticsUpdateDto> _remoteDiagnostics = new(StringComparer.Ordinal);
    private bool _disposed;

    internal SourceIntelligenceRemoteBridge(
        ITopics topics,
        Func<CancellationToken, IReadOnlyList<string>> listLiveMachines,
        Func<string, string, CancellationToken, IAsyncEnumerable<JsonElement>> openRemoteTopic,
        TextWriter? log = null)
    {
        _topics = topics;
        _listLiveMachines = listLiveMachines;
        _openRemoteTopic = openRemoteTopic;
        _log = log ?? TextWriter.Null;
        _topics.Unsubscribed += OnUnsubscribed;
    }

    internal IReadOnlyList<SourceLspStatusChangeDto> SnapshotStatuses()
    {
        lock (_gate) return [.. _remoteStatuses.Values];
    }

    internal IReadOnlyList<SourceDiagnosticsUpdateDto> SnapshotDiagnosticsUpdates()
    {
        lock (_gate) return [.. _remoteDiagnostics.Values];
    }

    internal void RecordRemoteStatus(SourceLspStatusChangeDto item)
    {
        var key = LspRuntime.LspStatusKey(item.Machine, item.Language, item.Root);
        lock (_gate) _remoteStatuses[key] = item;
    }

    internal void RecordRemoteDiagnostics(SourceDiagnosticsUpdateDto item)
    {
        var key = LspRuntime.DiagnosticsKey(item.Machine, item.Root);
        lock (_gate) _remoteDiagnostics[key] = item;
    }

    /// <summary>Starts bridging live remote machines for <paramref name="topic"/> without blocking <c>Topics</c>' lock.</summary>
    internal void EnsureSubscribed(string topic)
    {
        lock (_gate)
        {
            if (_disposed || _supervisors.ContainsKey(topic)) return;
            PruneDrainingLocked();
            var stop = new CancellationTokenSource();
            var wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
            var run = RunSupervisorAsync(topic, wakeup, stop.Token);
            _supervisors[topic] = new TopicSupervisor(stop, wakeup, run);
        }
    }

    /// <summary>Notifies active topic supervisors about a remote machine so pushes start forwarding immediately.</summary>
    internal void EnsureMachine(string machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName)) return;
        lock (_gate)
        {
            if (_disposed) return;
            _knownMachines.Add(machineName);
            foreach (var sup in _supervisors.Values)
                sup.Wakeup.Writer.TryWrite(true);
        }
    }

    private void OnUnsubscribed(string topic, string? key)
    {
        if (key is not null) return;
        if (topic is not (LspRuntime.LspStatusTopic or LspRuntime.DiagnosticsTopic)) return;

        TopicSupervisor? removed = null;
        lock (_gate)
        {
            if (!_supervisors.Remove(topic, out removed)) return;
            PruneDrainingLocked();
            _draining.Add((removed.Stop, removed.Run));
        }
        removed.Wakeup.Writer.TryComplete();
        try { removed.Stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task RunSupervisorAsync(string topic, Channel<bool> wakeup, CancellationToken ct)
    {
        // Yield immediately so we never run SQLite or socket I/O synchronously inside Topics.Subscribe's lock.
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
                    active[machine] = RunMachineTopicAsync(machine, topic, ct);
                }

                if (!await wakeup.Reader.WaitToReadAsync(ct)) break;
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
                try { await Task.WhenAll(active.Values); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private async Task RunMachineTopicAsync(string machine, string topic, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _openRemoteTopic(machine, topic, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (!frame.TryGetProperty("t", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    continue;
                var frameType = typeEl.GetString();
                if (frameType == "state" && frame.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in items.EnumerateArray())
                        if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("item", out var item))
                            PublishForwardedItem(machine, topic, item);
                }
                else if (frameType == "change" && frame.TryGetProperty("item", out var item))
                {
                    PublishForwardedItem(machine, topic, item);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CallFailed or MachineUnreachable or IOException or WebSocketException or ObjectDisposedException or JsonException)
        {
            _log.WriteLine($"sourceIntelligence: remote topic bridge ({machine}/{topic}) stopped: {error.Message}");
        }
    }

    private void PublishForwardedItem(string machine, string topic, JsonElement item)
    {
        if (topic == LspRuntime.LspStatusTopic)
        {
            var dto = item.Deserialize(SourceIntelligenceJson.Default.SourceLspStatusChangeDto);
            if (dto is null) return;
            var tagged = dto with { Machine = machine };
            var key = LspRuntime.LspStatusKey(machine, tagged.Language, tagged.Root);
            lock (_gate) _remoteStatuses[key] = tagged;
            _topics.Publish(LspRuntime.LspStatusTopic, key,
                JsonSerializer.Serialize(tagged, SourceIntelligenceJson.Default.SourceLspStatusChangeDto));
        }
        else if (topic == LspRuntime.DiagnosticsTopic)
        {
            var dto = item.Deserialize(SourceIntelligenceJson.Default.SourceDiagnosticsUpdateDto);
            if (dto is null) return;
            var tagged = dto with { Machine = machine };
            var key = LspRuntime.DiagnosticsKey(machine, tagged.Root);
            lock (_gate) _remoteDiagnostics[key] = tagged;
            _topics.Publish(LspRuntime.DiagnosticsTopic, key,
                JsonSerializer.Serialize(tagged, SourceIntelligenceJson.Default.SourceDiagnosticsUpdateDto));
        }
    }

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
            _log.WriteLine($"sourceIntelligence: failed to list live remote machines: {error.Message}");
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
        TopicSupervisor[] supervisors;
        (CancellationTokenSource Stop, Task Run)[] draining;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            supervisors = [.. _supervisors.Values];
            _supervisors.Clear();
            draining = [.. _draining];
            _draining.Clear();
        }
        _topics.Unsubscribed -= OnUnsubscribed;

        foreach (var sup in supervisors)
        {
            sup.Wakeup.Writer.TryComplete();
            try { sup.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var allTasks = supervisors.Select(s => s.Run).Concat(draining.Select(d => d.Run)).ToArray();
        if (allTasks.Length > 0)
        {
            try { await Task.WhenAll(allTasks); }
            catch (OperationCanceledException) { }
        }
        foreach (var sup in supervisors) sup.Stop.Dispose();
        foreach (var item in draining) item.Stop.Dispose();
    }
}

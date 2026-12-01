using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

/// <summary>
/// On-demand remote topic bridge for <c>agents-childTranscript</c> and <c>agents-subagents</c>.
/// Subscriptions use machine-scoped keys (<c>&lt;machine&gt;::&lt;id&gt;</c>), perform zero work while idle,
/// emit one post-attach sync invalidation after the remote subscription becomes active so commits during the
/// connect window are never missed, and cancel immediately when the last local subscriber leaves or on dispose.
/// </summary>
internal sealed class AgentsRemoteTopicBridge : IDisposable
{
    private const string KeySeparator = "::";

    private sealed class StreamEntry(CancellationTokenSource stop)
    {
        internal CancellationTokenSource Stop { get; } = stop;
        internal Task Run { get; set; } = Task.CompletedTask;
    }

    private readonly IAppDatabase _db;
    private readonly ITopics _topics;
    private readonly RemoteConnections? _connections;
    private readonly Func<string, string, string, CancellationToken, IAsyncEnumerable<JsonElement>>? _openRemoteTopic;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Topic, string LocalKey), StreamEntry> _entries = [];
    private readonly List<Task> _draining = [];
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
            if (_disposed || _entries.ContainsKey(mapKey)) return;
            PruneDrainingLocked();
            var stop = new CancellationTokenSource();
            var entry = new StreamEntry(stop);
            _entries[mapKey] = entry;
            entry.Run = ForwardAsync(topic, localKey!, remoteMachine, remoteKey, entry);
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
                if (_entries.Remove((topic, localKey), out var entry))
                {
                    toCancel.Add(entry);
                    _draining.Add(entry.Run);
                }
            }
            else
            {
                var keys = _entries.Keys.Where(k => k.Topic == topic).ToList();
                foreach (var k in keys)
                {
                    if (_entries.Remove(k, out var entry))
                    {
                        toCancel.Add(entry);
                        _draining.Add(entry.Run);
                    }
                }
            }
        }

        foreach (var entry in toCancel)
        {
            try { entry.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        List<StreamEntry> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _entries.Values];
            _entries.Clear();
            _draining.Clear();
        }
        foreach (var entry in all)
        {
            try { entry.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task ForwardAsync(
        string topic, string localKey, string remoteMachine, string remoteKey, StreamEntry entry)
    {
        // Yield immediately so no SQLite or network I/O ever runs inside Topics.Subscribe's lock.
        await Task.Yield();
        var ct = entry.Stop.Token;
        try
        {
            var frames = _openRemoteTopic is not null
                ? _openRemoteTopic(remoteMachine, topic, remoteKey, ct)
                : OpenViaConnectionsAsync(remoteMachine, topic, remoteKey, ct);

            await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            {
                if (frame.ValueKind != JsonValueKind.Object) continue;
                var type = frame.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : null;
                if (type == "state")
                {
                    PublishSyncInvalidation(topic, localKey, remoteKey);
                }
                else if (type == "change" && frame.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
                {
                    _topics.Publish(topic, localKey, item.GetRawText());
                }
                else if (type == "error")
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CallFailed or MachineUnreachable or IOException or WebSocketException or ObjectDisposedException or KeyNotFoundException)
        {
            // Disconnected or incompatible remote: exit quietly without polling.
        }
        finally
        {
            lock (_gate)
            {
                if (_entries.TryGetValue((topic, localKey), out var current) && ReferenceEquals(current, entry))
                    _entries.Remove((topic, localKey));
            }
            entry.Stop.Dispose();
        }
    }

    private async IAsyncEnumerable<JsonElement> OpenViaConnectionsAsync(
        string remoteMachine, string topic, string remoteKey, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_connections is null) yield break;
        var routeName = ResolveRouteName(remoteMachine, ct);
        if (string.IsNullOrWhiteSpace(routeName)) yield break;

        var owner = await _connections.CaptureProjectOwnerAsync(routeName, ct).ConfigureAwait(false);
        await foreach (var frame in owner.Machine.TopicFramesAsync(topic, owner.Binding, ct, key: remoteKey).ConfigureAwait(false))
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

using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

internal sealed record ReadChildTranscriptArgs(
    [property: JsonRequired] string ParentSessionId,
    [property: JsonRequired] string ChildId,
    string? Machine = null,
    int Limit = AgentsTranscriptFeature.DefaultLimit,
    long? BeforeSeq = null);

internal sealed record ChildTranscriptEntry(
    long Seq,
    string Role,
    string Text,
    string? ToolName,
    string? ToolState,
    long CreatedAtMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Command = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DurationMs = null);

internal sealed record ChildTranscriptSnapshot(
    string ChildId,
    string ParentSessionId,
    string? Title,
    string State,
    string Source,
    int TotalEntries,
    bool Truncated,
    IReadOnlyList<ChildTranscriptEntry> Entries);

internal sealed record ChildTranscriptUpdate(
    string ChildId,
    long LatestSeq,
    long UpdatedAtMs);

internal sealed record ListSubagentsArgs(
    [property: JsonRequired] string ParentSessionId,
    string? Machine = null,
    int Limit = AgentsTranscriptFeature.DefaultSubagentsLimit);

internal sealed record SessionSubagentSummary(
    string ChildId,
    string ItemId,
    string Title,
    string? Description,
    string State,
    string? StopReason,
    string? Error,
    long Seq,
    long UpdatedAtMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null);

internal sealed record SessionSubagentsSnapshot(
    string ParentSessionId,
    IReadOnlyList<SessionSubagentSummary> Subagents);

internal sealed record SessionSubagentsUpdate(
    string ParentSessionId,
    long LatestSeq,
    long UpdatedAtMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReadChildTranscriptArgs))]
[JsonSerializable(typeof(ChildTranscriptEntry))]
[JsonSerializable(typeof(ChildTranscriptSnapshot))]
[JsonSerializable(typeof(ChildTranscriptUpdate))]
[JsonSerializable(typeof(ListSubagentsArgs))]
[JsonSerializable(typeof(SessionSubagentSummary))]
[JsonSerializable(typeof(SessionSubagentsSnapshot))]
[JsonSerializable(typeof(SessionSubagentsUpdate))]
internal sealed partial class AgentsTranscriptJson : JsonSerializerContext;

/// <summary>
/// Bounded, live-updating child/sub-agent transcript reader (<c>agents/readChildTranscript</c>),
/// native sub-agent lister (<c>agents/listSubagents</c>), and push invalidation topics
/// (<c>agents-childTranscript</c>, <c>agents-subagents</c>) for the non-chat Agents panel.
/// Never exposes raw Chat <c>rows/*</c> streams or unbounded payloads, and performs zero work when idle.
/// </summary>
internal sealed partial class AgentsTranscriptFeature : IFeature, IDisposable
{
    internal const string ChildTranscriptTopic = "agents-childTranscript";
    internal const int DefaultLimit = 200;
    internal const int MaxLimit = 400;
    internal const int MaxEntryChars = 8000;
    internal const int MaxPayloadBytes = 512 * 1024;
    internal const long MaxProviderTailBytes = 2L * 1024 * 1024;
    private const long DeltaCoalesceMs = 250;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly IAppDatabase _db;
    private readonly EngineRuntime _engine;
    private readonly SessionStore _sessions;
    private readonly IAgentLauncher _launcher;
    private readonly RemoteConnections? _connections;
    private readonly ITopics? _topics;
    private readonly LiveHub? _hub;
    private readonly AgentsRemoteTopicBridge? _remoteBridge;
    private readonly Lock _deltaGate = new();
    private readonly Dictionary<string, long> _lastDeltaPublishMs = new(StringComparer.Ordinal);
    private bool _disposed;

    public AgentsTranscriptFeature(
        IAppDatabase db,
        EngineRuntime engine,
        SessionStore sessions,
        IAgentLauncher launcher,
        RemoteConnections? connections = null,
        ITopics? topics = null,
        LiveHub? hub = null,
        Func<string, string, string, CancellationToken, IAsyncEnumerable<JsonElement>>? openRemoteTopic = null)
    {
        _db = db;
        _engine = engine;
        _sessions = sessions;
        _launcher = launcher;
        _connections = connections;
        _topics = topics;
        _hub = hub;
        if (_topics is not null && (_connections is not null || openRemoteTopic is not null))
            _remoteBridge = new AgentsRemoteTopicBridge(_db, _topics, _connections, openRemoteTopic);
        if (_hub is not null && _topics is not null)
            _hub.Committed += OnRowsCommitted;
        if (_topics is not null)
            _topics.Unsubscribed += OnTopicUnsubscribed;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hub is not null) _hub.Committed -= OnRowsCommitted;
        if (_topics is not null) _topics.Unsubscribed -= OnTopicUnsubscribed;
        _remoteBridge?.Dispose();
        lock (_deltaGate) _lastDeltaPublishMs.Clear();
    }

    public void Register(ICallRegistry calls)
    {
        calls.Read(
            "agents",
            "readChildTranscript",
            AgentsTranscriptJson.Default.ReadChildTranscriptArgs,
            AgentsTranscriptJson.Default.ChildTranscriptSnapshot,
            ReadChildTranscriptAsync);
        calls.Read(
            "agents",
            "listSubagents",
            AgentsTranscriptJson.Default.ListSubagentsArgs,
            AgentsTranscriptJson.Default.SessionSubagentsSnapshot,
            ListSubagentsAsync);
        calls.Topic(
            ChildTranscriptTopic,
            AgentsTranscriptJson.Default.ChildTranscriptUpdate,
            update => update.ChildId,
            (key, call) =>
            {
                OnTopicSubscribed(ChildTranscriptTopic, key, call);
                return [];
            });
        calls.Topic(
            SubagentsTopic,
            AgentsTranscriptJson.Default.SessionSubagentsUpdate,
            update => update.ParentSessionId,
            (key, call) =>
            {
                OnTopicSubscribed(SubagentsTopic, key, call);
                return [];
            });
    }

    internal void OnTopicSubscribed(string topic, string? key, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");
        _remoteBridge?.TryEnsureSubscribed(topic, key);
    }

    internal async Task<ChildTranscriptSnapshot> ReadChildTranscriptAsync(
        ReadChildTranscriptArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(args.ParentSessionId) || string.IsNullOrWhiteSpace(args.ChildId))
            throw new CallBadArguments("parentSessionId and childId are required.");

        var parentId = args.ParentSessionId.Trim();
        var childId = args.ChildId.Trim();
        var limit = Math.Clamp(args.Limit <= 0 ? DefaultLimit : args.Limit, 1, MaxLimit);
        var beforeSeq = args.BeforeSeq is > 0 ? args.BeforeSeq : null;

        var targetMachine = ResolveRemoteTarget(args.Machine, parentId, childId);
        if (targetMachine is not null)
            return await ReadRemoteAsync(targetMachine, parentId, childId, limit, beforeSeq, call.Cancellation).ConfigureAwait(false);

        return ReadLocal(parentId, childId, limit, beforeSeq, call.Cancellation);
    }

    private void OnRowsCommitted(string sessionId, IReadOnlyList<StoredRow> rows)
    {
        if (_topics is null || rows.Count == 0)
            return;

        if (_topics.HasSubscribers(ChildTranscriptTopic, sessionId))
            PublishSessionRowsUpdate(sessionId, rows);

        long latestSubagentSeq = 0;
        long latestSubagentAt = 0;
        var hasSubagentRow = false;

        foreach (var row in rows)
        {
            if (row.Kind != RowKind.Subagent) continue;
            hasSubagentRow = true;
            if (row.Seq >= latestSubagentSeq)
            {
                latestSubagentSeq = row.Seq;
                latestSubagentAt = row.CreatedAt;
            }
            foreach (var candidate in ExtractSubagentChildIds(sessionId, row))
            {
                if (_topics.HasSubscribers(ChildTranscriptTopic, candidate))
                    PublishUpdate(candidate, row.Seq, row.CreatedAt);
            }
        }

        if (hasSubagentRow && _topics.HasSubscribers(SubagentsTopic, sessionId))
            PublishSubagentsUpdate(sessionId, latestSubagentSeq, latestSubagentAt);
    }

    private void PublishSessionRowsUpdate(string sessionId, IReadOnlyList<StoredRow> rows)
    {
        long latestSeq = 0;
        long latestAt = 0;
        var hasRelevant = false;
        var hasCommitted = false;

        foreach (var row in rows)
        {
            var isCommitted = row.Kind is RowKind.User or RowKind.Message or RowKind.Tool or RowKind.Error or RowKind.Turn;
            if (!isCommitted && row.Kind != RowKind.Delta) continue;
            hasRelevant = true;
            hasCommitted |= isCommitted;
            if (row.Seq >= latestSeq)
            {
                latestSeq = row.Seq;
                latestAt = row.CreatedAt;
            }
        }

        if (!hasRelevant) return;

        var now = Environment.TickCount64;
        if (!hasCommitted)
        {
            lock (_deltaGate)
            {
                if (_lastDeltaPublishMs.TryGetValue(sessionId, out var prev) && now - prev < DeltaCoalesceMs)
                    return;
                _lastDeltaPublishMs[sessionId] = now;
            }
        }
        else
        {
            lock (_deltaGate) _lastDeltaPublishMs[sessionId] = now;
        }

        PublishUpdate(sessionId, latestSeq, latestAt);
    }

    private void PublishUpdate(string childId, long latestSeq, long updatedAtMs)
    {
        if (_topics is null) return;
        var json = JsonSerializer.Serialize(
            new ChildTranscriptUpdate(childId, latestSeq, updatedAtMs),
            AgentsTranscriptJson.Default.ChildTranscriptUpdate);
        _topics.Publish(ChildTranscriptTopic, childId, json);
    }

    private void PublishSubagentsUpdate(string parentSessionId, long latestSeq, long updatedAtMs)
    {
        if (_topics is null) return;
        var json = JsonSerializer.Serialize(
            new SessionSubagentsUpdate(parentSessionId, latestSeq, updatedAtMs),
            AgentsTranscriptJson.Default.SessionSubagentsUpdate);
        _topics.Publish(SubagentsTopic, parentSessionId, json);
    }

    private void OnTopicUnsubscribed(string topic, string? key)
    {
        if (key is not null && _topics?.HasSubscribers(topic, key) == true)
            return;
        if (key is null && _topics is Topics.Topics concreteTopics && concreteTopics.HasSubscribers(topic))
            return;

        if (topic == ChildTranscriptTopic)
        {
            _remoteBridge?.Stop(topic, key);
            lock (_deltaGate)
            {
                if (key is null) _lastDeltaPublishMs.Clear();
                else _lastDeltaPublishMs.Remove(key);
            }
        }
        else if (topic == SubagentsTopic)
        {
            _remoteBridge?.Stop(topic, key);
        }
    }

    private static IEnumerable<string> ExtractSubagentChildIds(string parentSessionId, StoredRow row)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isHelper = row.Payload.ValueKind == JsonValueKind.Object &&
            row.Payload.TryGetProperty("helper", out var helperEl) &&
            helperEl.ValueKind == JsonValueKind.True;

        if (isHelper)
        {
            if (AgentsTranscriptRows.GetString(row.Payload, "sessionId") is { Length: > 0 } helperSid && seen.Add(helperSid))
                yield return helperSid;
            yield break;
        }

        if (row.ItemId is { Length: > 0 } itemId)
        {
            var normalized = ProviderTranscriptRegistry.NormalizeChildSessionId(itemId);
            if (normalized.Length > 0 && seen.Add(normalized))
                yield return normalized;
            if (seen.Add(itemId))
                yield return itemId;
        }

        if (row.Payload.ValueKind == JsonValueKind.Object &&
            AgentsTranscriptRows.GetString(row.Payload, "sessionId") is { Length: > 0 } payloadSid &&
            !string.Equals(payloadSid, parentSessionId, StringComparison.Ordinal) &&
            seen.Add(payloadSid))
        {
            yield return payloadSid;
        }
    }

    private string? ResolveRemoteTarget(string? requestedMachine, string parentId, string childId)
    {
        if (!string.IsNullOrWhiteSpace(requestedMachine))
        {
            var trimmed = requestedMachine.Trim();
            if (!string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmed, _engine.Machine, StringComparison.Ordinal))
                return trimmed;
        }

        if (!string.IsNullOrEmpty(childId) && _sessions.Get(childId)?.Machine is { Length: > 0 } childRoute)
            return childRoute;
        if (_sessions.Get(parentId)?.Machine is { Length: > 0 } parentRoute)
            return parentRoute;

        return null;
    }

    private async Task<ChildTranscriptSnapshot> ReadRemoteAsync(
        string targetMachine, string parentId, string childId, int limit, long? beforeSeq, CancellationToken ct)
    {
        Exception? disconnectError = null;
        RemoteMachine? remote = null;
        try
        {
            remote = _connections?.ByName(targetMachine) ?? TryByEngineMachine(targetMachine);
        }
        catch (MachineUnreachable error)
        {
            disconnectError = error;
        }

        if (remote is not null)
        {
            try
            {
                var remoteArgs = JsonSerializer.SerializeToElement(
                    new ReadChildTranscriptArgs(parentId, childId, null, limit, beforeSeq),
                    AgentsTranscriptJson.Default.ReadChildTranscriptArgs);
                var raw = await remote.CallAsync("agents", "readChildTranscript", remoteArgs, false, ct).ConfigureAwait(false);
                _remoteBridge?.ReattachDisconnected(isSocketOpen: true, routeFilter: remote.Name);
                return raw.Deserialize(AgentsTranscriptJson.Default.ChildTranscriptSnapshot)
                    ?? throw new CallFailed("Remote machine returned an invalid child transcript snapshot.");
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is MachineUnreachable or IOException or WebSocketException or ObjectDisposedException)
            {
                disconnectError = error;
            }
        }

        // Offline fallback: summarize from cached remote_rows if this child's rows or sub-agent metadata were cached.
        var cached = TryReadCachedRemoteRows(targetMachine, parentId, childId, limit, beforeSeq, ct);
        if (cached is not null) return cached;

        if (disconnectError is MachineUnreachable unreachable)
            throw unreachable;
        throw new MachineUnreachable(targetMachine, disconnectError?.Message ?? "Remote machine is disconnected.", disconnectError);
    }

    private RemoteMachine? TryByEngineMachine(string machine)
    {
        try { return _connections?.ByEngineMachine(_db, machine); }
        catch (KeyNotFoundException) { return null; }
    }

    private ChildTranscriptSnapshot ReadLocal(string parentId, string childId, int limit, long? beforeSeq, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = _db.OpenSnapshot(ct);

        var sessionChild = scope.QueryFirst("""
            SELECT s.session_id, CAST(s.title AS BLOB), COALESCE(e.activity_state, e.state, 'idle'), s.agent, s.acp_session_id
            FROM session_info s
            LEFT JOIN engine_session e ON e.id=s.session_id AND e.machine=$machine
            WHERE s.session_id=$child AND s.parent_session_id=$parent
            LIMIT 1
            """, r => new ChildRecord(
                r.Text(0),
                r.IsNull(1) ? null : StrictUtf8.GetString(r.Blob(1)),
                r.IsNull(2) ? "idle" : r.Text(2),
                r.IsNull(3) ? null : r.Text(3),
                r.IsNull(4) ? null : r.Text(4)),
            new SqlArg("$child", childId), new("$parent", parentId), new("$machine", _engine.Machine));

        if (sessionChild is null)
        {
            sessionChild = scope.QueryFirst("""
                SELECT e.id, CAST(e.title AS BLOB), COALESCE(e.activity_state, e.state, 'idle'), e.provider, e.provider_session_id
                FROM engine_session e
                WHERE e.id=$child AND e.parent_id=$parent AND e.machine=$machine
                LIMIT 1
                """, r => new ChildRecord(
                    r.Text(0),
                    r.IsNull(1) ? null : StrictUtf8.GetString(r.Blob(1)),
                    r.IsNull(2) ? "idle" : r.Text(2),
                    r.IsNull(3) ? null : r.Text(3),
                    r.IsNull(4) ? null : r.Text(4)),
                new SqlArg("$child", childId), new("$parent", parentId), new("$machine", _engine.Machine));
        }

        var subagentRow = ReadSubagentRow(scope, "rows", null, parentId, childId);
        if (sessionChild is null && subagentRow is null)
            throw new CallFailed("Child agent was not found for this parent session.", "not_found");

        var title = !string.IsNullOrWhiteSpace(sessionChild?.Title) ? sessionChild.Title : subagentRow?.Title;
        var state = sessionChild?.State ?? subagentRow?.State ?? "idle";

        // 1. Prefer summarized session rows stored in SQLite for this child session.
        var fromRows = AgentsTranscriptRows.ReadRowsSummary(scope, "rows", null, childId, limit, beforeSeq, ct);
        if (fromRows.Entries.Count > 0 || beforeSeq is not null)
        {
            return new ChildTranscriptSnapshot(
                childId, parentId, title, state, "session_rows",
                fromRows.Total, fromRows.Truncated, fromRows.Entries);
        }

        // 2. Fall back to provider-native child transcript file via provider adapter boundary.
        var providerResult = TryReadProviderChildTranscript(scope, parentId, childId, sessionChild, subagentRow, limit, ct);
        if (providerResult is not null)
        {
            var projected = AgentsTranscriptRows.ProjectTranscriptEntries(providerResult.Entries);
            return new ChildTranscriptSnapshot(
                childId, parentId, string.IsNullOrWhiteSpace(title) ? providerResult.DerivedTitle : title, state, "provider_transcript",
                providerResult.TotalSeen, providerResult.Truncated || projected.Count < providerResult.Entries.Count, projected);
        }

        // 3. Fall back to subagent card metadata when no transcript file exists yet.
        if (subagentRow is not null)
        {
            var summaryEntries = BuildSubagentMetadataEntries(subagentRow);
            return new ChildTranscriptSnapshot(
                childId, parentId, title, state,
                summaryEntries.Count > 0 ? "subagent_summary" : "unavailable",
                summaryEntries.Count, false, summaryEntries);
        }

        return new ChildTranscriptSnapshot(childId, parentId, title, state, "unavailable", 0, false, []);
    }

    private ChildTranscriptSnapshot? TryReadCachedRemoteRows(
        string routeOrMachine, string parentId, string childId, int limit, long? beforeSeq, CancellationToken ct)
    {
        using var scope = _db.OpenSnapshot(ct);
        var childMachine = ResolveCachedRemoteMachine(scope, routeOrMachine, childId);
        if (childMachine is not null)
        {
            var info = _sessions.Get(scope, childId);
            if (info is not null && info.ParentSessionId != parentId)
                throw new CallFailed("Child agent was not found for this parent session.", "not_found");

            var summary = AgentsTranscriptRows.ReadRowsSummary(scope, "remote_rows", childMachine, childId, limit, beforeSeq, ct);
            if (summary.Entries.Count > 0 || info is not null)
            {
                return new ChildTranscriptSnapshot(
                    childId, parentId, info?.Title, "idle",
                    summary.Entries.Count > 0 ? "session_rows" : "unavailable",
                    summary.Total, summary.Truncated, summary.Entries);
            }
        }

        // Also check cached native sub-agent card metadata stored under the parent in remote_rows.
        var parentMachine = ResolveCachedRemoteMachine(scope, routeOrMachine, parentId);
        if (parentMachine is not null)
        {
            var subagentRow = ReadSubagentRow(scope, "remote_rows", parentMachine, parentId, childId);
            if (subagentRow is not null)
            {
                var entries = BuildSubagentMetadataEntries(subagentRow);
                return new ChildTranscriptSnapshot(
                    childId, parentId, subagentRow.Title, subagentRow.State,
                    entries.Count > 0 ? "subagent_summary" : "unavailable",
                    entries.Count, false, entries);
            }
        }

        return null;
    }

    private TranscriptReadResult? TryReadProviderChildTranscript(
        IReadScope scope,
        string parentId,
        string childId,
        ChildRecord? sessionChild,
        SubagentMetadata? subagentRow,
        int limit,
        CancellationToken ct)
    {
        var parent = scope.QueryFirst("""
            SELECT agent, acp_session_id FROM session_info WHERE session_id=$id LIMIT 1
            """, r => (Agent: r.IsNull(0) ? null : r.Text(0), Acp: r.IsNull(1) ? null : r.Text(1)),
            new SqlArg("$id", parentId));

        var agentId = sessionChild?.Agent ?? parent.Agent;
        if (string.IsNullOrWhiteSpace(agentId)) return null;

        var descriptor = _launcher.Agents.FirstOrDefault(a =>
            string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.VendorFamily, agentId, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null) return null;

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        if (descriptor.Env is not null)
        {
            foreach (var pair in descriptor.Env) env[pair.Key] = pair.Value;
        }

        var family = string.IsNullOrWhiteSpace(descriptor.VendorFamily) ? descriptor.Id : descriptor.VendorFamily;
        var providerHome = AccountContext.ConfigHome(family, env);
        if (string.IsNullOrWhiteSpace(providerHome) || !Directory.Exists(providerHome)) return null;

        var rawNativeId = sessionChild?.AcpSessionId ?? subagentRow?.ItemId ?? childId;
        var nativeChildId = ProviderTranscriptRegistry.NormalizeChildSessionId(rawNativeId);
        var adapter = ProviderTranscriptRegistry.ForVendorFamily(family);
        var path = adapter.DiscoverChildTranscript(providerHome, parent.Acp ?? "", nativeChildId, ct);
        if (path is null || !File.Exists(path)) return null;

        return adapter.ReadEntries(path, expectedSessionId: null, limit, MaxProviderTailBytes, MaxEntryChars, ct);
    }

    private sealed record ChildRecord(string Id, string? Title, string State, string? Agent, string? AcpSessionId);
}

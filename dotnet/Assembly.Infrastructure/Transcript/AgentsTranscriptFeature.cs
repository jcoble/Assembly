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

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReadChildTranscriptArgs))]
[JsonSerializable(typeof(ChildTranscriptEntry))]
[JsonSerializable(typeof(ChildTranscriptSnapshot))]
[JsonSerializable(typeof(ChildTranscriptUpdate))]
internal sealed partial class AgentsTranscriptJson : JsonSerializerContext;

/// <summary>
/// Bounded, live-updating child/sub-agent transcript reader (<c>agents/readChildTranscript</c>) and push
/// invalidation topic (<c>agents-childTranscript</c>) for the non-chat Agents panel. Never exposes raw Chat
/// <c>rows/*</c> streams or unbounded payloads, and performs zero work when no subscriber watches a child.
/// </summary>
internal sealed class AgentsTranscriptFeature : IFeature, IDisposable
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
        LiveHub? hub = null)
    {
        _db = db;
        _engine = engine;
        _sessions = sessions;
        _launcher = launcher;
        _connections = connections;
        _topics = topics;
        _hub = hub;
        if (_hub is not null && _topics is not null)
        {
            _hub.Committed += OnRowsCommitted;
            _topics.Unsubscribed += OnTopicUnsubscribed;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hub is not null) _hub.Committed -= OnRowsCommitted;
        if (_topics is not null) _topics.Unsubscribed -= OnTopicUnsubscribed;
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
        calls.Topic(
            ChildTranscriptTopic,
            AgentsTranscriptJson.Default.ChildTranscriptUpdate,
            update => update.ChildId,
            (_, call) =>
            {
                if (call.Peer is not OwnerPeer)
                    throw new CallFailed("Owner access is required.", "forbidden");
                return [];
            });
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

        foreach (var row in rows)
        {
            if (row.Kind != RowKind.Subagent) continue;
            var childId = ExtractSubagentChildId(row);
            if (childId is not null && _topics.HasSubscribers(ChildTranscriptTopic, childId))
                PublishUpdate(childId, row.Seq, row.CreatedAt);
        }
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

    private void OnTopicUnsubscribed(string topic, string? key)
    {
        if (topic != ChildTranscriptTopic) return;
        lock (_deltaGate)
        {
            if (key is null) _lastDeltaPublishMs.Clear();
            else _lastDeltaPublishMs.Remove(key);
        }
    }

    private static string? ExtractSubagentChildId(StoredRow row)
    {
        if (row.Payload.ValueKind == JsonValueKind.Object &&
            AgentsTranscriptRows.GetString(row.Payload, "sessionId") is { Length: > 0 } sid)
            return sid;
        if (row.ItemId is { Length: > 0 } itemId)
            return itemId.StartsWith("subagent:", StringComparison.Ordinal) ? itemId["subagent:".Length..] : itemId;
        return null;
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

        if (_sessions.Get(childId)?.Machine is { Length: > 0 } childRoute)
            return childRoute;
        if (_sessions.Get(parentId)?.Machine is { Length: > 0 } parentRoute)
            return parentRoute;

        return null;
    }

    private async Task<ChildTranscriptSnapshot> ReadRemoteAsync(
        string targetMachine, string parentId, string childId, int limit, long? beforeSeq, CancellationToken ct)
    {
        var remote = _connections?.ByName(targetMachine) ?? TryByEngineMachine(targetMachine);
        if (remote is not null)
        {
            var remoteArgs = JsonSerializer.SerializeToElement(
                new ReadChildTranscriptArgs(parentId, childId, null, limit, beforeSeq),
                AgentsTranscriptJson.Default.ReadChildTranscriptArgs);
            var raw = await remote.CallAsync("agents", "readChildTranscript", remoteArgs, false, ct).ConfigureAwait(false);
            return raw.Deserialize(AgentsTranscriptJson.Default.ChildTranscriptSnapshot)
                ?? throw new CallFailed("Remote machine returned an invalid child transcript snapshot.");
        }

        // Offline fallback: summarize from cached remote_rows if this child's rows were previously cached.
        var cached = TryReadCachedRemoteRows(targetMachine, parentId, childId, limit, beforeSeq, ct);
        if (cached is not null) return cached;

        throw new MachineUnreachable(targetMachine, "Remote machine is disconnected.");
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

        var subagentRow = ReadSubagentRow(scope, parentId, childId);
        if (sessionChild is null && subagentRow is null)
            throw new CallFailed("Child agent was not found for this parent session.", "not_found");

        var title = sessionChild?.Title ?? subagentRow?.Title;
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
                childId, parentId, title ?? providerResult.DerivedTitle, state, "provider_transcript",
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
        var machine = scope.QueryFirst("""
            SELECT machine FROM remote_history
            WHERE session_id=$child AND (route_machine=$target OR machine=$target)
            LIMIT 1
            """, r => r.Text(0), new SqlArg("$child", childId), new("$target", routeOrMachine));
        if (machine is null) return null;

        var info = _sessions.Get(scope, childId);
        if (info is not null && info.ParentSessionId != parentId)
            throw new CallFailed("Child agent was not found for this parent session.", "not_found");

        var summary = AgentsTranscriptRows.ReadRowsSummary(scope, "remote_rows", machine, childId, limit, beforeSeq, ct);
        return new ChildTranscriptSnapshot(
            childId, parentId, info?.Title, "idle",
            summary.Entries.Count > 0 ? "session_rows" : "unavailable",
            summary.Total, summary.Truncated, summary.Entries);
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

        var nativeChildId = sessionChild?.AcpSessionId ?? subagentRow?.ItemId ?? childId;
        var adapter = ProviderTranscriptRegistry.ForVendorFamily(family);
        var path = adapter.DiscoverChildTranscript(providerHome, parent.Acp ?? "", nativeChildId, ct);
        if (path is null || !File.Exists(path)) return null;

        return adapter.ReadEntries(path, expectedSessionId: null, limit, MaxProviderTailBytes, MaxEntryChars, ct);
    }

    private static SubagentMetadata? ReadSubagentRow(IReadScope scope, string parentId, string childId)
    {
        var row = scope.QueryFirst("""
            SELECT seq, item_id, payload, created_at FROM rows
            WHERE session_id=$parent AND kind='subagent'
              AND (item_id=$child OR item_id='subagent:' || $child OR json_extract(payload,'$.sessionId')=$child)
            ORDER BY seq DESC LIMIT 1
            """, r => (Seq: r.Long(0), ItemId: r.IsNull(1) ? childId : r.Text(1), Payload: r.Text(2), CreatedAt: r.Long(3)),
            new SqlArg("$parent", parentId), new("$child", childId));
        if (row.Payload is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(row.Payload);
            var p = doc.RootElement;
            return new SubagentMetadata(
                row.Seq,
                row.ItemId,
                AgentsTranscriptRows.GetString(p, "title"),
                AgentsTranscriptRows.GetString(p, "description"),
                AgentsTranscriptRows.GetString(p, "state") ?? "idle",
                AgentsTranscriptRows.GetString(p, "stopReason"),
                AgentsTranscriptRows.GetString(p, "error"),
                row.CreatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<ChildTranscriptEntry> BuildSubagentMetadataEntries(SubagentMetadata meta)
    {
        var entries = new List<ChildTranscriptEntry>();
        if (!string.IsNullOrWhiteSpace(meta.Description))
            entries.Add(new ChildTranscriptEntry(meta.Seq, "status", ProviderTranscriptRegistry.Clip(meta.Description, MaxEntryChars), null, meta.State, meta.CreatedAtMs));
        if (!string.IsNullOrWhiteSpace(meta.Error))
            entries.Add(new ChildTranscriptEntry(meta.Seq + 1, "error", ProviderTranscriptRegistry.Clip(meta.Error, MaxEntryChars), null, "failed", meta.CreatedAtMs));
        else if (entries.Count == 0 && !string.IsNullOrWhiteSpace(meta.StopReason))
            entries.Add(new ChildTranscriptEntry(meta.Seq, "status", $"Finished ({meta.StopReason})", null, meta.State, meta.CreatedAtMs));
        return entries;
    }

    private sealed record ChildRecord(string Id, string? Title, string State, string? Agent, string? AcpSessionId);
    private sealed record SubagentMetadata(long Seq, string ItemId, string? Title, string? Description, string State, string? StopReason, string? Error, long CreatedAtMs);
}

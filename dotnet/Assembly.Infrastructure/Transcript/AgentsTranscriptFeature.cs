using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

internal sealed record ReadChildTranscriptArgs(
    [property: JsonRequired] string ParentSessionId,
    [property: JsonRequired] string ChildId,
    string? Machine = null,
    int Limit = 40);

internal sealed record ChildTranscriptEntry(
    long Seq,
    string Role,
    string Text,
    string? ToolName,
    string? ToolState,
    long CreatedAtMs);

internal sealed record ChildTranscriptSnapshot(
    string ChildId,
    string ParentSessionId,
    string? Title,
    string State,
    string Source,
    int TotalEntries,
    bool Truncated,
    IReadOnlyList<ChildTranscriptEntry> Entries);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReadChildTranscriptArgs))]
[JsonSerializable(typeof(ChildTranscriptEntry))]
[JsonSerializable(typeof(ChildTranscriptSnapshot))]
internal sealed partial class AgentsTranscriptJson : JsonSerializerContext;

/// <summary>
/// Bounded, summarized child/sub-agent transcript preview (<c>agents/readChildTranscript</c>) for the non-chat
/// Agents panel. Never exposes raw Chat <c>rows/*</c> streams or unbounded payloads.
/// </summary>
internal sealed class AgentsTranscriptFeature(
    IAppDatabase db,
    EngineRuntime engine,
    SessionStore sessions,
    IAgentLauncher launcher,
    RemoteConnections? connections = null) : IFeature
{
    internal const int DefaultLimit = 40;
    internal const int MaxLimit = 100;
    internal const int MaxEntryChars = 1000;
    internal const int MaxPayloadBytes = 64 * 1024;
    internal const long MaxProviderTailBytes = 512L * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public void Register(ICallRegistry calls) =>
        calls.Read(
            "agents",
            "readChildTranscript",
            AgentsTranscriptJson.Default.ReadChildTranscriptArgs,
            AgentsTranscriptJson.Default.ChildTranscriptSnapshot,
            ReadChildTranscriptAsync);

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

        var targetMachine = ResolveRemoteTarget(args.Machine, parentId, childId);
        if (targetMachine is not null)
            return await ReadRemoteAsync(targetMachine, parentId, childId, limit, call.Cancellation).ConfigureAwait(false);

        return ReadLocal(parentId, childId, limit, call.Cancellation);
    }

    private string? ResolveRemoteTarget(string? requestedMachine, string parentId, string childId)
    {
        if (!string.IsNullOrWhiteSpace(requestedMachine))
        {
            var trimmed = requestedMachine.Trim();
            if (!string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmed, engine.Machine, StringComparison.Ordinal))
                return trimmed;
        }

        if (sessions.Get(childId)?.Machine is { Length: > 0 } childRoute)
            return childRoute;
        if (sessions.Get(parentId)?.Machine is { Length: > 0 } parentRoute)
            return parentRoute;

        return null;
    }

    private async Task<ChildTranscriptSnapshot> ReadRemoteAsync(
        string targetMachine, string parentId, string childId, int limit, CancellationToken ct)
    {
        var remote = connections?.ByName(targetMachine) ?? TryByEngineMachine(targetMachine);
        if (remote is not null)
        {
            var remoteArgs = JsonSerializer.SerializeToElement(
                new ReadChildTranscriptArgs(parentId, childId, null, limit),
                AgentsTranscriptJson.Default.ReadChildTranscriptArgs);
            var raw = await remote.CallAsync("agents", "readChildTranscript", remoteArgs, false, ct).ConfigureAwait(false);
            return raw.Deserialize(AgentsTranscriptJson.Default.ChildTranscriptSnapshot)
                ?? throw new CallFailed("Remote machine returned an invalid child transcript snapshot.");
        }

        // Offline fallback: summarize from cached remote_rows if this child's rows were previously cached.
        var cached = TryReadCachedRemoteRows(targetMachine, parentId, childId, limit, ct);
        if (cached is not null) return cached;

        throw new MachineUnreachable(targetMachine, "Remote machine is disconnected.");
    }

    private RemoteMachine? TryByEngineMachine(string machine)
    {
        try { return connections?.ByEngineMachine(db, machine); }
        catch (KeyNotFoundException) { return null; }
    }

    private ChildTranscriptSnapshot ReadLocal(string parentId, string childId, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = db.OpenSnapshot(ct);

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
            new SqlArg("$child", childId), new("$parent", parentId), new("$machine", engine.Machine));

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
                new SqlArg("$child", childId), new("$parent", parentId), new("$machine", engine.Machine));
        }

        var subagentRow = ReadSubagentRow(scope, parentId, childId);
        if (sessionChild is null && subagentRow is null)
            throw new CallFailed("Child agent was not found for this parent session.", "not_found");

        var title = sessionChild?.Title ?? subagentRow?.Title;
        var state = sessionChild?.State ?? subagentRow?.State ?? "idle";

        // 1. Prefer summarized session rows stored in SQLite for this child session.
        var fromRows = ReadRowsSummary(scope, "rows", null, childId, limit, ct);
        if (fromRows.Entries.Count > 0)
        {
            return new ChildTranscriptSnapshot(
                childId, parentId, title, state, "session_rows",
                fromRows.Total, fromRows.Truncated, fromRows.Entries);
        }

        // 2. Fall back to provider-native child transcript file via provider adapter boundary.
        var providerResult = TryReadProviderChildTranscript(scope, parentId, childId, sessionChild, subagentRow, limit, ct);
        if (providerResult is not null)
        {
            var projected = ProjectTranscriptEntries(providerResult.Entries);
            return new ChildTranscriptSnapshot(
                childId, parentId, title ?? providerResult.DerivedTitle, state, "provider_transcript",
                providerResult.TotalSeen, providerResult.Truncated, projected);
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
        string routeOrMachine, string parentId, string childId, int limit, CancellationToken ct)
    {
        using var scope = db.OpenSnapshot(ct);
        var machine = scope.QueryFirst("""
            SELECT machine FROM remote_history
            WHERE session_id=$child AND (route_machine=$target OR machine=$target)
            LIMIT 1
            """, r => r.Text(0), new SqlArg("$child", childId), new("$target", routeOrMachine));
        if (machine is null) return null;

        var info = sessions.Get(scope, childId);
        if (info is not null && info.ParentSessionId != parentId)
            throw new CallFailed("Child agent was not found for this parent session.", "not_found");

        var summary = ReadRowsSummary(scope, "remote_rows", machine, childId, limit, ct);
        return new ChildTranscriptSnapshot(
            childId, parentId, info?.Title, "idle",
            summary.Entries.Count > 0 ? "session_rows" : "unavailable",
            summary.Total, summary.Truncated, summary.Entries);
    }

    private static (List<ChildTranscriptEntry> Entries, int Total, bool Truncated) ReadRowsSummary(
        IReadScope scope, string table, string? remoteMachine, string sessionId, int limit, CancellationToken ct)
    {
        var whereMachine = remoteMachine is null ? "" : "machine=$machine AND ";
        var args = remoteMachine is null
            ? new SqlArg[] { new("$session", sessionId), new("$limit", limit + 1) }
            : [new("$machine", remoteMachine), new("$session", sessionId), new("$limit", limit + 1)];

        var rawRows = scope.Query($"""
            SELECT seq, kind, payload, created_at FROM {table}
            WHERE {whereMachine}session_id=$session AND kind IN ('user','message','tool','error')
            ORDER BY seq DESC
            LIMIT $limit
            """, r => (Seq: r.Long(0), Kind: r.Text(1), Payload: r.Text(2), CreatedAt: r.Long(3)), args);

        var queryTruncated = rawRows.Count > limit;
        var truncated = queryTruncated;
        if (queryTruncated) rawRows.RemoveAt(rawRows.Count - 1);
        rawRows.Reverse();

        var entries = new List<ChildTranscriptEntry>(rawRows.Count);
        var totalBytes = 0;
        foreach (var row in rawRows)
        {
            ct.ThrowIfCancellationRequested();
            if (SummarizeRow(row.Seq, row.Kind, row.Payload, row.CreatedAt) is not { } entry)
                continue;
            var entryBytes = Encoding.UTF8.GetByteCount(entry.Text) + 128;
            if (entries.Count > 0 && totalBytes + entryBytes > MaxPayloadBytes)
            {
                truncated = true;
                break;
            }
            entries.Add(entry);
            totalBytes += entryBytes;
        }

        var total = entries.Count;
        if (truncated)
        {
            var countArgs = remoteMachine is null
                ? new SqlArg[] { new("$session", sessionId) }
                : [new("$machine", remoteMachine), new("$session", sessionId)];
            var rowCount = scope.QueryFirst($"""
                SELECT COUNT(*) FROM {table}
                WHERE {whereMachine}session_id=$session AND kind IN ('user','message','tool','error')
                """, r => r.Long(0), countArgs);
            total = (int)Math.Min(int.MaxValue, Math.Max(rowCount, entries.Count));
        }

        return (entries, total, truncated);
    }

    private static ChildTranscriptEntry? SummarizeRow(long seq, string kind, string payloadJson, long createdAtMs)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadJson); }
        catch (JsonException) { return null; }

        using (doc)
        {
            var p = doc.RootElement;
            if (p.ValueKind != JsonValueKind.Object) return null;

            switch (kind)
            {
                case "user":
                    {
                        var text = p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                        if (string.IsNullOrWhiteSpace(text)) return null;
                        return new ChildTranscriptEntry(seq, "user", ProviderTranscriptRegistry.Clip(text, MaxEntryChars), null, null, createdAtMs);
                    }
                case "message":
                    {
                        var text = ExtractMessageText(p);
                        if (string.IsNullOrWhiteSpace(text)) return null;
                        return new ChildTranscriptEntry(seq, "assistant", ProviderTranscriptRegistry.Clip(text, MaxEntryChars), null, null, createdAtMs);
                    }
                case "tool":
                    {
                        var toolName = GetString(p, "title") ?? GetString(p, "kind") ?? "tool";
                        var toolState = GetString(p, "state");
                        var summary = GetString(p, "summary") ?? GetString(p, "path") ?? toolName;
                        return new ChildTranscriptEntry(seq, "tool", ProviderTranscriptRegistry.Clip(summary, 400), toolName, toolState, createdAtMs);
                    }
                case "error":
                    {
                        var message = GetString(p, "message");
                        if (string.IsNullOrWhiteSpace(message)) return null;
                        return new ChildTranscriptEntry(seq, "error", ProviderTranscriptRegistry.Clip(message, MaxEntryChars), null, null, createdAtMs);
                    }
                default:
                    return null;
            }
        }
    }

    private static string ExtractMessageText(JsonElement payload)
    {
        if (payload.TryGetProperty("text", out var plain) && plain.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(plain.GetString()))
            return plain.GetString()!;

        if (!payload.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var builder = new StringBuilder();
        CollectBlockText(blocks, builder, MaxEntryChars + 64);
        return builder.ToString().Trim();
    }

    private static void CollectBlockText(JsonElement node, StringBuilder builder, int limit)
    {
        if (builder.Length >= limit) return;
        switch (node.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    CollectBlockText(item, builder, limit);
                    if (builder.Length >= limit) return;
                }
                break;
            case JsonValueKind.Object:
                if (node.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.String)
                {
                    if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1])) builder.Append(' ');
                    builder.Append(val.GetString());
                    return;
                }
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Name is "parts" or "items" or "rows" or "cells" or "blocks" or "code")
                        CollectBlockText(prop.Value, builder, limit);
                    else if (prop.Name == "text" && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1])) builder.Append(' ');
                        builder.Append(prop.Value.GetString());
                    }
                    if (builder.Length >= limit) return;
                }
                break;
        }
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

        var descriptor = launcher.Agents.FirstOrDefault(a =>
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

    private static List<ChildTranscriptEntry> ProjectTranscriptEntries(IReadOnlyList<ImportedTranscriptEntry> entries)
    {
        var list = new List<ChildTranscriptEntry>(entries.Count);
        var totalBytes = 0;
        long seq = 1;
        foreach (var entry in entries)
        {
            var clipped = ProviderTranscriptRegistry.Clip(entry.Text, MaxEntryChars);
            var bytes = Encoding.UTF8.GetByteCount(clipped) + 128;
            if (list.Count > 0 && totalBytes + bytes > MaxPayloadBytes) break;
            list.Add(new ChildTranscriptEntry(seq++, entry.Role, clipped, entry.ToolName, entry.ToolState, entry.TimestampMs));
            totalBytes += bytes;
        }
        return list;
    }

    private static SubagentMetadata? ReadSubagentRow(IReadScope scope, string parentId, string childId)
    {
        var row = scope.QueryFirst("""
            SELECT seq, item_id, payload, created_at FROM rows
            WHERE session_id=$parent AND kind='subagent'
              AND (item_id=$child OR json_extract(payload,'$.sessionId')=$child)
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
                GetString(p, "title"),
                GetString(p, "description"),
                GetString(p, "state") ?? "idle",
                GetString(p, "stopReason"),
                GetString(p, "error"),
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

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record ChildRecord(string Id, string? Title, string State, string? Agent, string? AcpSessionId);
    private sealed record SubagentMetadata(long Seq, string ItemId, string? Title, string? Description, string State, string? StopReason, string? Error, long CreatedAtMs);
}

using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Transcript;

/// <summary>
/// Bounded SQLite row and provider-transcript projection helpers for <see cref="AgentsTranscriptFeature"/>.
/// Collapses multi-row tool updates by <c>item_id</c>, preserves rich markdown replies and tool metadata,
/// and enforces payload budgets from the newest tail backwards so the latest activity is never dropped.
/// </summary>
internal static class AgentsTranscriptRows
{
    private const int MaxToolTextChars = 1000;
    private const int MaxOpenDeltaRows = 500;

    internal static (List<ChildTranscriptEntry> Entries, int Total, bool Truncated) ReadRowsSummary(
        IReadScope scope,
        string table,
        string? remoteMachine,
        string sessionId,
        int limit,
        long? beforeSeq,
        CancellationToken ct)
    {
        var whereMachine = remoteMachine is null ? "" : "r.machine=$machine AND ";
        var firstWhereMachine = remoteMachine is null ? "" : "first_r.machine=r.machine AND ";
        var newerWhereMachine = remoteMachine is null ? "" : "newer.machine=r.machine AND ";
        var args = BuildQueryArgs(remoteMachine, sessionId, beforeSeq, limit + 1);

        var rawRows = scope.Query($"""
            SELECT r.seq, r.kind, r.item_id, r.payload, r.created_at,
                   CASE WHEN r.item_id IS NOT NULL AND r.kind = 'tool'
                        THEN (SELECT MIN(first_r.created_at) FROM {table} first_r
                              WHERE {firstWhereMachine}first_r.session_id = r.session_id
                                AND first_r.item_id = r.item_id
                                AND first_r.kind = 'tool')
                        ELSE NULL END
            FROM {table} r
            WHERE {whereMachine}r.session_id=$session
              AND r.kind IN ('user','message','tool','error')
              AND ($beforeSeq IS NULL OR r.seq < $beforeSeq)
              AND (r.item_id IS NULL OR NOT EXISTS (
                    SELECT 1 FROM {table} newer
                    WHERE {newerWhereMachine}newer.session_id = r.session_id
                      AND newer.item_id = r.item_id
                      AND newer.kind = r.kind
                      AND newer.seq > r.seq))
            ORDER BY r.seq DESC
            LIMIT $limit
            """,
            r => new RawTranscriptRow(
                r.Long(0),
                r.Text(1),
                r.IsNull(2) ? null : r.Text(2),
                r.Text(3),
                r.Long(4),
                r.IsNull(5) ? null : r.Long(5)),
            args);

        var queryTruncated = rawRows.Count > limit;
        var truncated = queryTruncated;
        if (queryTruncated) rawRows.RemoveAt(rawRows.Count - 1);

        var candidatesNewestFirst = new List<ChildTranscriptEntry>(rawRows.Count + 1);

        if (beforeSeq is null)
        {
            foreach (var streaming in ReadOpenStreamingDeltas(scope, table, remoteMachine, sessionId, ct))
                candidatesNewestFirst.Add(streaming);
        }

        foreach (var row in rawRows)
        {
            ct.ThrowIfCancellationRequested();
            if (SummarizeRow(row.Seq, row.Kind, row.Payload, row.CreatedAt, row.FirstCreatedAt) is { } entry)
                candidatesNewestFirst.Add(entry);
        }

        candidatesNewestFirst.Sort((left, right) => right.Seq.CompareTo(left.Seq));

        var kept = ApplyPayloadBudgetNewestFirst(candidatesNewestFirst, ref truncated);
        kept.Reverse();

        var total = kept.Count;
        if (truncated || beforeSeq is not null)
        {
            var countArgs = remoteMachine is null
                ? new SqlArg[] { new("$session", sessionId) }
                : [new("$machine", remoteMachine), new("$session", sessionId)];
            var rowCount = scope.QueryFirst($"""
                SELECT COUNT(*) FROM {table} r
                WHERE {whereMachine}r.session_id=$session
                  AND r.kind IN ('user','message','tool','error')
                  AND (r.item_id IS NULL OR NOT EXISTS (
                        SELECT 1 FROM {table} newer
                        WHERE {newerWhereMachine}newer.session_id = r.session_id
                          AND newer.item_id = r.item_id
                          AND newer.kind = r.kind
                          AND newer.seq > r.seq))
                """, r => r.Long(0), countArgs);
            total = (int)Math.Min(int.MaxValue, Math.Max(rowCount, kept.Count));
        }

        return (kept, total, truncated);
    }

    internal static List<ChildTranscriptEntry> ProjectTranscriptEntries(IReadOnlyList<ImportedTranscriptEntry> entries)
    {
        var projected = new List<ChildTranscriptEntry>(entries.Count);
        long seq = 1;
        foreach (var entry in entries)
        {
            var maxChars = entry.Role == "tool" ? MaxToolTextChars : AgentsTranscriptFeature.MaxEntryChars;
            var clipped = ProviderTranscriptRegistry.Clip(entry.Text, maxChars);
            var command = entry.Command is null ? null : ProviderTranscriptRegistry.Clip(entry.Command, MaxToolTextChars);
            projected.Add(new ChildTranscriptEntry(seq++, entry.Role, clipped, entry.ToolName, entry.ToolState, entry.TimestampMs, Command: command));
        }
        projected.Reverse();
        var truncated = false;
        var kept = ApplyPayloadBudgetNewestFirst(projected, ref truncated);
        kept.Reverse();
        return kept;
    }

    internal static ChildTranscriptEntry? SummarizeRow(
        long seq, string kind, string payloadJson, long createdAtMs, long? firstCreatedAtMs = null)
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
                        var text = GetString(p, "text");
                        if (string.IsNullOrWhiteSpace(text)) return null;
                        return new ChildTranscriptEntry(
                            seq, "user", ProviderTranscriptRegistry.Clip(text, AgentsTranscriptFeature.MaxEntryChars),
                            null, null, createdAtMs);
                    }
                case "message":
                    {
                        var text = ExtractMessageText(p);
                        if (string.IsNullOrWhiteSpace(text)) return null;
                        return new ChildTranscriptEntry(
                            seq, "assistant", ProviderTranscriptRegistry.Clip(text, AgentsTranscriptFeature.MaxEntryChars),
                            null, null, createdAtMs);
                    }
                case "tool":
                    {
                        var toolKind = GetString(p, "kind");
                        var toolName = GetString(p, "name") ?? GetString(p, "title") ?? toolKind ?? "tool";
                        var toolState = GetString(p, "state");
                        var rawSummary = GetString(p, "summary");
                        var rawPath = GetString(p, "path");
                        var displayText = !string.IsNullOrWhiteSpace(rawSummary)
                            ? rawSummary
                            : !string.IsNullOrWhiteSpace(rawPath)
                                ? rawPath
                                : toolName;
                        var command = GetString(p, "command")
                            ?? (string.Equals(toolKind, "execute", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rawSummary)
                                ? rawSummary
                                : null);
                        var durationMs = GetLong(p, "durationMs")
                            ?? (firstCreatedAtMs is long started && createdAtMs > started ? createdAtMs - started : null);
                        return new ChildTranscriptEntry(
                            seq,
                            "tool",
                            ProviderTranscriptRegistry.Clip(displayText, MaxToolTextChars),
                            toolName,
                            toolState,
                            createdAtMs,
                            toolKind,
                            command is null ? null : ProviderTranscriptRegistry.Clip(command, MaxToolTextChars),
                            durationMs);
                    }
                case "error":
                    {
                        var message = GetString(p, "message");
                        if (string.IsNullOrWhiteSpace(message)) return null;
                        return new ChildTranscriptEntry(
                            seq, "error", ProviderTranscriptRegistry.Clip(message, AgentsTranscriptFeature.MaxEntryChars),
                            null, null, createdAtMs);
                    }
                default:
                    return null;
            }
        }
    }

    internal static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? GetLong(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    private static SqlArg[] BuildQueryArgs(string? remoteMachine, string sessionId, long? beforeSeq, int limit) =>
        remoteMachine is null
            ? [new("$session", sessionId), new("$beforeSeq", beforeSeq), new("$limit", limit)]
            : [new("$machine", remoteMachine), new("$session", sessionId), new("$beforeSeq", beforeSeq), new("$limit", limit)];

    private static List<ChildTranscriptEntry> ReadOpenStreamingDeltas(
        IReadScope scope,
        string table,
        string? remoteMachine,
        string sessionId,
        CancellationToken ct)
    {
        var whereMachine = remoteMachine is null ? "" : "d.machine=$machine AND ";
        var mWhereMachine = remoteMachine is null ? "" : "m.machine=d.machine AND ";
        var args = remoteMachine is null
            ? new SqlArg[] { new("$session", sessionId), new("$limit", MaxOpenDeltaRows) }
            : [new("$machine", remoteMachine), new("$session", sessionId), new("$limit", MaxOpenDeltaRows)];

        var deltas = scope.Query($"""
            SELECT d.seq, d.item_id, d.payload, d.created_at FROM {table} d
            WHERE {whereMachine}d.session_id=$session AND d.kind='delta'
              AND (d.item_id IS NULL OR NOT EXISTS (
                    SELECT 1 FROM {table} m
                    WHERE {mWhereMachine}m.session_id = d.session_id
                      AND m.item_id = d.item_id
                      AND m.kind = 'message'))
            ORDER BY d.seq DESC
            LIMIT $limit
            """,
            r => (Seq: r.Long(0), ItemId: r.IsNull(1) ? "" : r.Text(1), Payload: r.Text(2), CreatedAt: r.Long(3)),
            args);

        if (deltas.Count == 0) return [];
        deltas.Reverse();

        var byItem = new Dictionary<string, (long MaxSeq, long CreatedAt, StringBuilder Text)>(StringComparer.Ordinal);
        foreach (var delta in deltas)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = ExtractDeltaText(delta.Payload);
            if (string.IsNullOrEmpty(chunk)) continue;
            if (!byItem.TryGetValue(delta.ItemId, out var acc))
                acc = (delta.Seq, delta.CreatedAt, new StringBuilder());
            if (acc.Text.Length < AgentsTranscriptFeature.MaxEntryChars + 64)
                acc.Text.Append(chunk);
            byItem[delta.ItemId] = (Math.Max(acc.MaxSeq, delta.Seq), Math.Max(acc.CreatedAt, delta.CreatedAt), acc.Text);
        }

        var result = new List<ChildTranscriptEntry>(byItem.Count);
        foreach (var acc in byItem.Values)
        {
            var text = ProviderTranscriptRegistry.Clip(acc.Text.ToString(), AgentsTranscriptFeature.MaxEntryChars);
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(new ChildTranscriptEntry(acc.MaxSeq, "assistant", text, null, "streaming", acc.CreatedAt));
        }
        return result;
    }

    private static string? ExtractDeltaText(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? GetString(doc.RootElement, "text") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<ChildTranscriptEntry> ApplyPayloadBudgetNewestFirst(
        List<ChildTranscriptEntry> entriesNewestFirst, ref bool truncated)
    {
        var kept = new List<ChildTranscriptEntry>(entriesNewestFirst.Count);
        var totalBytes = 0;
        foreach (var entry in entriesNewestFirst)
        {
            var entryBytes = Encoding.UTF8.GetByteCount(entry.Text)
                + (entry.Command is null ? 0 : Encoding.UTF8.GetByteCount(entry.Command))
                + 160;
            if (kept.Count > 0 && totalBytes + entryBytes > AgentsTranscriptFeature.MaxPayloadBytes)
            {
                truncated = true;
                break;
            }
            kept.Add(entry);
            totalBytes += entryBytes;
        }
        return kept;
    }

    private static string ExtractMessageText(JsonElement payload)
    {
        if (payload.TryGetProperty("text", out var plain) && plain.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(plain.GetString()))
            return plain.GetString()!;

        if (!payload.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var builder = new StringBuilder();
        CollectBlockText(blocks, builder, AgentsTranscriptFeature.MaxEntryChars + 64);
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

    private sealed record RawTranscriptRow(long Seq, string Kind, string? ItemId, string Payload, long CreatedAt, long? FirstCreatedAt);
}

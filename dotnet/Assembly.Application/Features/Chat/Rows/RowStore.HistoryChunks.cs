using System.Text;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows.History;
using Assembly.Domain.Rows;

namespace Assembly.Application.Features.Chat.Rows;

public sealed partial class RowStore
{
    /// <summary>Summarizes one session's persisted history bounds and byte size in a single read snapshot.</summary>
    public HistoryFacts ReadHistoryFacts(string sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var snapshot = _db.OpenSnapshot(ct);
        var rowFacts = snapshot.QueryFirst("""
            SELECT MIN(seq), MAX(seq), COUNT(*), COALESCE(SUM(length(CAST(payload AS BLOB)) + 96), 0)
            FROM rows WHERE session_id = $session;
            """, row => (
                Low: row.IsNull(0) ? (long?)null : row.Long(0),
                High: row.IsNull(1) ? (long?)null : row.Long(1),
                Count: row.Long(2),
                Bytes: row.Long(3)),
            new SqlArg("$session", sessionId));
        var toolBytes = snapshot.QueryFirst("""
            SELECT COALESCE(SUM(
              COALESCE(length(CAST(input AS BLOB)), 0) +
              COALESCE(length(CAST(output AS BLOB)), 0) +
              COALESCE(length(CAST(diff AS BLOB)), 0)), 0)
            FROM tool_details WHERE session_id = $session;
            """, row => row.Long(0), new SqlArg("$session", sessionId));
        return new HistoryFacts(rowFacts.Low, rowFacts.High, rowFacts.Count, rowFacts.Bytes + toolBytes, OpenRun(sessionId));
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> of rows newest-first below <paramref name="beforeSeq"/>, bundles their
    /// matching <c>tool_details</c>, and returns a single gzipped chunk payload. Always includes at least one row.
    /// </summary>
    public HistoryChunkReply ReadHistoryChunkBefore(string sessionId, long beforeSeq, int maxBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var budget = Math.Clamp(maxBytes, 1, MaxPageBytes);
        const int batchLimit = 500;
        var rows = new List<HistoryChunkRow>();
        var toolIds = new HashSet<string>(StringComparer.Ordinal);
        var details = new List<HistoryChunkToolDetail>();
        long chunkBytes = 0;
        var cursor = beforeSeq;
        var hasMore = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = _db.Query(
                $"SELECT {Columns} FROM rows WHERE session_id = $session AND seq < $before ORDER BY seq DESC LIMIT $limit;",
                ReadRow, ct, new SqlArg("$session", sessionId), new SqlArg("$before", cursor), new SqlArg("$limit", batchLimit + 1));
            var batchHasMore = batch.Count > batchLimit;
            var count = Math.Min(batch.Count, batchLimit);
            var stopped = false;

            for (var i = 0; i < count; i++)
            {
                var row = batch[i];
                var rowBytes = Encoding.UTF8.GetByteCount(row.Payload.GetRawText()) + 96L;
                HistoryChunkToolDetail? detail = null;
                long detailBytes = 0;
                if (row.Kind == RowKind.Tool && row.ItemId is { Length: > 0 } itemId && !toolIds.Contains(itemId))
                {
                    if (ReadToolCall(sessionId, itemId, RowsFeature.ToolCap, RowsFeature.ToolCap, ct) is { } stored)
                    {
                        detail = new HistoryChunkToolDetail(itemId, stored.Summary, stored.Input, stored.Output,
                            stored.Diff, stored.Path, stored.OutputBytes, stored.DiffBytes, stored.OutputTruncated, stored.Terminals);
                        detailBytes = (stored.Input is null ? 0L : Encoding.UTF8.GetByteCount(stored.Input))
                            + (stored.Output is null ? 0L : Encoding.UTF8.GetByteCount(stored.Output))
                            + (stored.Diff is null ? 0L : Encoding.UTF8.GetByteCount(stored.Diff));
                    }
                }

                if (rows.Count > 0 && chunkBytes + rowBytes + detailBytes > budget)
                {
                    hasMore = true;
                    stopped = true;
                    break;
                }

                rows.Add(new HistoryChunkRow(row.Seq, row.RunId, row.ItemId, row.Kind, row.Payload, row.CreatedAt));
                chunkBytes += rowBytes;
                if (detail is not null && row.ItemId is not null)
                {
                    toolIds.Add(row.ItemId);
                    details.Add(detail);
                    chunkBytes += detailBytes;
                }
                cursor = row.Seq;
            }

            if (stopped) break;
            if (!batchHasMore) { hasMore = false; break; }
            if (chunkBytes >= budget) { hasMore = true; break; }
        }

        // Order oldest-first inside the chunk for deterministic replay/readability while tracking exact bounds.
        rows.Reverse();
        var lowSeq = rows.Count > 0 ? rows[0].Seq : (long?)null;
        var highSeq = rows.Count > 0 ? rows[^1].Seq : (long?)null;
        var encoded = HistoryGzip.Compress(new HistoryChunkPayload(rows, details));
        return new HistoryChunkReply(encoded, lowSeq, highSeq, chunkBytes, hasMore, OpenRun(sessionId));
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> of rows oldest-first above <paramref name="afterSeq"/>, bundling their
    /// matching <c>tool_details</c> in a gzipped chunk for incremental tail catch-up and one-time gap repair.
    /// </summary>
    public HistoryChunkReply ReadHistoryChunkAfter(string sessionId, long afterSeq, int maxBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var budget = Math.Clamp(maxBytes, 1, MaxPageBytes);
        const int batchLimit = 500;
        var rows = new List<HistoryChunkRow>();
        var toolIds = new HashSet<string>(StringComparer.Ordinal);
        var details = new List<HistoryChunkToolDetail>();
        long chunkBytes = 0;
        var cursor = afterSeq;
        var hasMore = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = _db.Query(
                $"SELECT {Columns} FROM rows WHERE session_id = $session AND seq > $after ORDER BY seq ASC LIMIT $limit;",
                ReadRow, ct, new SqlArg("$session", sessionId), new SqlArg("$after", cursor), new SqlArg("$limit", batchLimit + 1));
            var batchHasMore = batch.Count > batchLimit;
            var count = Math.Min(batch.Count, batchLimit);
            var stopped = false;

            for (var i = 0; i < count; i++)
            {
                var row = batch[i];
                var rowBytes = Encoding.UTF8.GetByteCount(row.Payload.GetRawText()) + 96L;
                HistoryChunkToolDetail? detail = null;
                long detailBytes = 0;
                if (row.Kind == RowKind.Tool && row.ItemId is { Length: > 0 } itemId && !toolIds.Contains(itemId))
                {
                    if (ReadToolCall(sessionId, itemId, RowsFeature.ToolCap, RowsFeature.ToolCap, ct) is { } stored)
                    {
                        detail = new HistoryChunkToolDetail(itemId, stored.Summary, stored.Input, stored.Output,
                            stored.Diff, stored.Path, stored.OutputBytes, stored.DiffBytes, stored.OutputTruncated, stored.Terminals);
                        detailBytes = (stored.Input is null ? 0L : Encoding.UTF8.GetByteCount(stored.Input))
                            + (stored.Output is null ? 0L : Encoding.UTF8.GetByteCount(stored.Output))
                            + (stored.Diff is null ? 0L : Encoding.UTF8.GetByteCount(stored.Diff));
                    }
                }

                if (rows.Count > 0 && chunkBytes + rowBytes + detailBytes > budget)
                {
                    hasMore = true;
                    stopped = true;
                    break;
                }

                rows.Add(new HistoryChunkRow(row.Seq, row.RunId, row.ItemId, row.Kind, row.Payload, row.CreatedAt));
                chunkBytes += rowBytes;
                if (detail is not null && row.ItemId is not null)
                {
                    toolIds.Add(row.ItemId);
                    details.Add(detail);
                    chunkBytes += detailBytes;
                }
                cursor = row.Seq;
            }

            if (stopped) break;
            if (!batchHasMore) { hasMore = false; break; }
            if (chunkBytes >= budget) { hasMore = true; break; }
        }

        var lowSeq = rows.Count > 0 ? rows[0].Seq : (long?)null;
        var highSeq = rows.Count > 0 ? rows[^1].Seq : (long?)null;
        var encoded = HistoryGzip.Compress(new HistoryChunkPayload(rows, details));
        return new HistoryChunkReply(encoded, lowSeq, highSeq, chunkBytes, hasMore, OpenRun(sessionId));
    }
}

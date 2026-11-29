using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows.Markdown;
using Assembly.Domain.Rows;

namespace Assembly.Application.Features.Chat.Rows.History;

/// <summary>
/// Owner-scoped local SQLite cache for remote session transcripts and tool details.
/// Every row is keyed by <c>(machine, session_id)</c> so two remotes can never collide and unqualified local rows
/// can never poison an authenticated owner's cache. Disconnects preserve cached history; only explicit machine
/// removal/uninstall or a detected remote journal reset purges it.
/// </summary>
public sealed class RemoteHistoryStore(IAppDatabase db)
{
    public const int DefaultDownloadChunkBytes = 512 * 1024;

    private readonly IAppDatabase _db = db;
    private readonly IAtomicWriter _writer = db.Writer;

    public RemoteHistoryCoverage? GetCoverage(string machine, string sessionId, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT machine, route_machine, session_id, low_seq, high_seq, remote_high_seq, row_count,
                   total_bytes, covered_bytes, start_complete, download_complete
            FROM remote_history WHERE machine = $machine AND session_id = $session;
            """, ReadCoverage, ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId));

    /// <summary>Finds the newest cached remote coverage for a saved route name (used when opening a cached session offline).</summary>
    public RemoteHistoryCoverage? GetCoverageByRoute(string routeMachine, string sessionId, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT machine, route_machine, session_id, low_seq, high_seq, remote_high_seq, row_count,
                   total_bytes, covered_bytes, start_complete, download_complete
            FROM remote_history WHERE route_machine = $route AND session_id = $session
            ORDER BY updated_at DESC LIMIT 1;
            """, ReadCoverage, ct, new SqlArg("$route", routeMachine), new SqlArg("$session", sessionId));

    public bool HasRows(string machine, string sessionId, CancellationToken ct = default) =>
        _db.QueryFirst("SELECT EXISTS(SELECT 1 FROM remote_rows WHERE machine = $machine AND session_id = $session);",
            row => row.Long(0) != 0, ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId));

    public long RowCountInRange(string machine, string sessionId, long lowSeq, long highSeq, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT COUNT(*) FROM remote_rows
            WHERE machine = $machine AND session_id = $session AND seq >= $low AND seq <= $high;
            """, row => row.Long(0), ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId),
            new SqlArg("$low", lowSeq), new SqlArg("$high", highSeq));

    public long LastSeq(string machine, string sessionId, CancellationToken ct = default) =>
        _db.QueryFirst("SELECT COALESCE(MAX(seq), 0) FROM remote_rows WHERE machine = $machine AND session_id = $session;",
            row => row.Long(0), ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId));

    /// <summary>The active run id if the newest cached turn row is still <c>started</c>, else null.</summary>
    public string? OpenRun(string machine, string sessionId, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT run_id, json_extract(payload, '$.state') FROM remote_rows
            WHERE machine = $machine AND session_id = $session AND kind = 'turn'
            ORDER BY seq DESC LIMIT 1;
            """, row => row.Text(1) == "started" ? Text(row, 0) : null, ct,
            new SqlArg("$machine", machine), new SqlArg("$session", sessionId));

    /// <summary>Pages cached remote rows using the exact same byte-budget slicing as local <see cref="RowStore.PageBefore"/>.</summary>
    public RowPage PageBefore(
        string machine,
        string sessionId,
        long before,
        int limit,
        int? maxBytes,
        CancellationToken ct = default,
        bool localOnly = false)
    {
        var picked = 0L;
        var rows = _db.Query(Schema.RemotePageBefore, reader =>
        {
            picked = reader.Long(9);
            var payload = reader.Text(5);
            using var doc = JsonDocument.Parse(payload);
            var row = new StoredRow(reader.Text(0), reader.Long(1), Text(reader, 2), Text(reader, 3), reader.Text(4),
                doc.RootElement.Clone(), reader.Long(6))
            {
                FirstSeq = reader.Long(7)
            };
            return reader.IsNull(8) ? row : row with
            {
                Payload = JsonSerializer.SerializeToElement(
                    new DeltaPayload(0, SafeMarkdown.Parse(reader.Text(8)), reader.Text(8)), RowJsonContext.Rows.DeltaPayload)
            };
        }, ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$before", before), new SqlArg("$limit", limit));

        var page = RowStore.ApplyByteBudget(rows, picked, limit, maxBytes);
        if (!localOnly)
        {
            var coverage = GetCoverage(machine, sessionId, ct);
            if (coverage is not null && !coverage.StartComplete)
                page = page with { HasBefore = true };
        }
        return page;
    }

    /// <summary>Saves one downloaded chunk of rows and tool details atomically, ensuring Markdown blocks are pre-parsed once.</summary>
    public RemoteHistoryCoverage SaveChunk(
        string machine,
        string routeMachine,
        string sessionId,
        HistoryChunkPayload payload,
        long remoteHighSeq,
        long rowCount,
        long totalBytes,
        long coveredBytes,
        long nowMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return _writer.Write("remote_history.chunk", scope =>
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRouteMachineAllowed(scope, routeMachine))
                throw new OperationCanceledException(ct);

            long? chunkLow = null;
            long? chunkHigh = null;
            foreach (var row in payload.Rows)
            {
                chunkLow = chunkLow is null ? row.Seq : Math.Min(chunkLow.Value, row.Seq);
                chunkHigh = chunkHigh is null ? row.Seq : Math.Max(chunkHigh.Value, row.Seq);
                var prepared = EnsureMarkdownBlocks(row.Kind, row.Payload);
                UpsertRow(scope, machine, sessionId, row.Seq, row.RunId, row.ItemId, row.Kind, prepared, row.CreatedAt);
            }
            foreach (var detail in payload.ToolDetails)
                UpsertToolDetail(scope, machine, sessionId, detail);

            var existing = ReadCoverage(scope, machine, sessionId);
            var nextLow = MinNullable(existing?.LowSeq, chunkLow);
            var nextHigh = MaxNullable(existing?.HighSeq, chunkHigh);
            var nextRemoteHigh = Math.Max(existing?.RemoteHighSeq ?? 0, remoteHighSeq);
            var nextTotal = Math.Max(existing?.TotalBytes ?? 0, totalBytes);
            var nextCovered = Math.Clamp(Math.Max(existing?.CoveredBytes ?? 0, coveredBytes), 0, nextTotal > 0 ? nextTotal : long.MaxValue);
            var nextRowCount = Math.Max(existing?.RowCount ?? 0, rowCount);
            var startComplete = existing?.StartComplete == true;
            var downloadComplete = existing?.DownloadComplete == true;

            UpsertCoverage(scope, machine, routeMachine, sessionId, nextLow, nextHigh, nextRemoteHigh,
                nextRowCount, nextTotal, nextCovered, startComplete, downloadComplete, nowMs);
            return new RemoteHistoryCoverage(machine, routeMachine, sessionId, nextLow, nextHigh, nextRemoteHigh,
                nextRowCount, nextTotal, nextCovered, startComplete, downloadComplete);
        });
    }

    /// <summary>Saves a single live-pushed remote row into the owner-scoped cache before/as the UI receives it.</summary>
    public void SaveLiveRow(string machine, string routeMachine, StoredRow row, long nowMs, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        _writer.Write("remote_history.live", scope =>
        {
            if (ct.IsCancellationRequested || !IsRouteMachineAllowed(scope, routeMachine))
                return 0;
            var prepared = EnsureMarkdownBlocks(row.Kind, row.Payload);
            UpsertRow(scope, machine, row.SessionId, row.Seq, row.RunId, row.ItemId, row.Kind, prepared, row.CreatedAt);
            if (row.Kind == RowKind.Tool && !string.IsNullOrEmpty(row.ItemId))
            {
                // Invalidate any partial tool detail cached while the tool was running so the next read fetches final output.
                scope.Execute("DELETE FROM remote_tool_details WHERE machine = $machine AND session_id = $session AND item_id = $item;",
                    new SqlArg("$machine", machine), new SqlArg("$session", row.SessionId), new SqlArg("$item", row.ItemId));
            }
            var existing = ReadCoverage(scope, machine, row.SessionId);
            var nextLow = MinNullable(existing?.LowSeq, row.Seq);
            var nextHigh = MaxNullable(existing?.HighSeq, row.Seq);
            var nextRemoteHigh = Math.Max(existing?.RemoteHighSeq ?? 0, row.Seq);
            var rowBytes = Encoding.UTF8.GetByteCount(prepared) + 96;
            var nextTotal = (existing?.TotalBytes ?? 0) + rowBytes;
            var nextCovered = (existing?.CoveredBytes ?? 0) + rowBytes;
            var nextCount = (existing?.RowCount ?? 0) + 1;
            UpsertCoverage(scope, machine, routeMachine, row.SessionId, nextLow, nextHigh, nextRemoteHigh,
                nextCount, nextTotal, nextCovered, existing?.StartComplete ?? false, existing?.DownloadComplete ?? false, nowMs);
            return 0;
        });
    }

    /// <summary>Marks a remote session's history download complete after its one-time gap check succeeds.</summary>
    public RemoteHistoryCoverage MarkComplete(
        string machine,
        string routeMachine,
        string sessionId,
        long? lowSeq,
        long? highSeq,
        long rowCount,
        long totalBytes,
        long nowMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return _writer.Write("remote_history.complete", scope =>
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRouteMachineAllowed(scope, routeMachine))
                throw new OperationCanceledException(ct);
            var existing = ReadCoverage(scope, machine, sessionId);
            var nextLow = MinNullable(existing?.LowSeq, lowSeq);
            var nextHigh = MaxNullable(existing?.HighSeq, highSeq);
            var nextRemoteHigh = Math.Max(existing?.RemoteHighSeq ?? 0, highSeq ?? 0);
            var nextTotal = Math.Max(existing?.TotalBytes ?? 0, totalBytes);
            var nextCount = Math.Max(existing?.RowCount ?? 0, rowCount);
            UpsertCoverage(scope, machine, routeMachine, sessionId, nextLow, nextHigh, nextRemoteHigh,
                nextCount, nextTotal, nextTotal, startComplete: true, downloadComplete: true, nowMs);
            return new RemoteHistoryCoverage(machine, routeMachine, sessionId, nextLow, nextHigh, nextRemoteHigh,
                nextCount, nextTotal, nextTotal, StartComplete: true, DownloadComplete: true);
        });
    }

    /// <summary>Caches an individual tool detail fetched on demand from a remote machine.</summary>
    public void SaveToolDetail(string machine, string sessionId, string itemId, StoredToolCall detail, string? routeMachine = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        _writer.Write("remote_history.tool", scope =>
        {
            if (ct.IsCancellationRequested || !IsRouteMachineAllowed(scope, routeMachine))
                return 0;
            UpsertToolDetail(scope, machine, sessionId, new HistoryChunkToolDetail(
                itemId, detail.Summary, detail.Input, detail.Output, detail.Diff, detail.Path,
                detail.OutputBytes, detail.DiffBytes, detail.OutputTruncated, detail.Terminals));
            return 0;
        });
    }

    /// <summary>
    /// Fences history cache writes against concurrent <see cref="Sessions.MachineStore.Remove"/> on the
    /// same atomic SQLite writer so an in-flight download can never repopulate a removed machine's cache.
    /// </summary>
    private static bool IsRouteMachineAllowed(IWriteScope scope, string? routeMachine)
    {
        if (string.IsNullOrWhiteSpace(routeMachine)) return true;
        if (scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='saved_machines';", row => row.Long(0)) == 0)
            return true;
        return scope.QueryFirst("SELECT COUNT(*) FROM saved_machines WHERE name = $name;", row => row.Long(0), new SqlArg("$name", routeMachine)) > 0;
    }

    public StoredToolCall? ReadToolCall(string machine, string sessionId, string itemId, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT summary, input, output, diff, path, output_bytes, diff_bytes, output_truncated, terminals_json
            FROM remote_tool_details WHERE machine = $machine AND session_id = $session AND item_id = $item;
            """, ReadToolDetail, ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$item", itemId));

    /// <summary>Looks up a cached tool detail by route name (used when expanding a tool row offline or without an explicit machine id).</summary>
    public StoredToolCall? ReadToolCallByRoute(string routeMachine, string sessionId, string itemId, CancellationToken ct = default) =>
        _db.QueryFirst("""
            SELECT d.summary, d.input, d.output, d.diff, d.path, d.output_bytes, d.diff_bytes, d.output_truncated, d.terminals_json
            FROM remote_tool_details d
            JOIN remote_history h ON h.machine = d.machine AND h.session_id = d.session_id
            WHERE h.route_machine = $route AND d.session_id = $session AND d.item_id = $item
            ORDER BY h.updated_at DESC LIMIT 1;
            """, ReadToolDetail, ct, new SqlArg("$route", routeMachine), new SqlArg("$session", sessionId), new SqlArg("$item", itemId));

    /// <summary>True only when the newest cached row for this tool is already in a terminal state (completed/failed/cancelled).</summary>
    public bool IsToolTerminal(string machine, string sessionId, string itemId, CancellationToken ct = default) =>
        IsTerminalToolState(_db.QueryFirst("""
            SELECT json_extract(payload, '$.state') FROM remote_rows
            WHERE machine = $machine AND session_id = $session AND kind = 'tool' AND item_id = $item
            ORDER BY seq DESC LIMIT 1;
            """, row => Text(row, 0), ct, new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$item", itemId)));

    /// <summary>True only when the newest cached row for this tool under the route machine is already terminal.</summary>
    public bool IsToolTerminalByRoute(string routeMachine, string sessionId, string itemId, CancellationToken ct = default) =>
        IsTerminalToolState(_db.QueryFirst("""
            SELECT json_extract(r.payload, '$.state')
            FROM remote_rows r
            JOIN remote_history h ON h.machine = r.machine AND h.session_id = r.session_id
            WHERE h.route_machine = $route AND r.session_id = $session AND r.kind = 'tool' AND r.item_id = $item
            ORDER BY h.updated_at DESC, r.seq DESC LIMIT 1;
            """, row => Text(row, 0), ct, new SqlArg("$route", routeMachine), new SqlArg("$session", sessionId), new SqlArg("$item", itemId)));

    private static bool IsTerminalToolState(string? state) =>
        state is "completed" or "failed" or "cancelled";

    /// <summary>Purges one remote session's local cache (called when its authoritative remote journal shrank or reset).</summary>
    public void PurgeSession(string machine, string sessionId) =>
        _writer.Write("remote_history.purge_session", scope =>
        {
            scope.Execute("DELETE FROM remote_rows WHERE machine = $machine AND session_id = $session;",
                new SqlArg("$machine", machine), new SqlArg("$session", sessionId));
            scope.Execute("DELETE FROM remote_tool_details WHERE machine = $machine AND session_id = $session;",
                new SqlArg("$machine", machine), new SqlArg("$session", sessionId));
            scope.Execute("DELETE FROM remote_history WHERE machine = $machine AND session_id = $session;",
                new SqlArg("$machine", machine), new SqlArg("$session", sessionId));
            return 0;
        });

    /// <summary>Purges every cached remote session belonging to a removed/uninstalled machine inside the caller's transaction.</summary>
    public static void PurgeRouteMachine(IWriteScope scope, string routeMachine)
    {
        scope.Execute("""
            DELETE FROM remote_rows WHERE (machine, session_id) IN (
              SELECT machine, session_id FROM remote_history WHERE route_machine = $route);
            """, new SqlArg("$route", routeMachine));
        scope.Execute("""
            DELETE FROM remote_tool_details WHERE (machine, session_id) IN (
              SELECT machine, session_id FROM remote_history WHERE route_machine = $route);
            """, new SqlArg("$route", routeMachine));
        scope.Execute("DELETE FROM remote_history WHERE route_machine = $route;", new SqlArg("$route", routeMachine));
    }

    /// <summary>Seeds a complete cached remote session directly inside a seed transaction (used by DevSeed).</summary>
    public static void SeedComplete(
        IWriteScope scope,
        string machine,
        string routeMachine,
        string sessionId,
        IReadOnlyList<StoredRow> rows,
        IReadOnlyList<ToolDetail> details,
        long nowMs)
    {
        long totalBytes = 0;
        long? lowSeq = null;
        long? highSeq = null;
        foreach (var row in rows)
        {
            lowSeq = lowSeq is null ? row.Seq : Math.Min(lowSeq.Value, row.Seq);
            highSeq = highSeq is null ? row.Seq : Math.Max(highSeq.Value, row.Seq);
            var prepared = EnsureMarkdownBlocks(row.Kind, row.Payload);
            totalBytes += Encoding.UTF8.GetByteCount(prepared) + 96;
            UpsertRow(scope, machine, sessionId, row.Seq, row.RunId, row.ItemId, row.Kind, prepared, row.CreatedAt);
        }
        foreach (var detail in details)
        {
            var outputBytes = detail.Output is null ? 0L : Encoding.UTF8.GetByteCount(detail.Output);
            var diffBytes = detail.Diff is null ? 0L : Encoding.UTF8.GetByteCount(detail.Diff);
            totalBytes += outputBytes + diffBytes + (detail.Input is null ? 0L : Encoding.UTF8.GetByteCount(detail.Input));
            var summary = rows.LastOrDefault(r => r.Kind == RowKind.Tool && r.ItemId == detail.ItemId)
                is { } toolRow && toolRow.Payload.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : null;
            UpsertToolDetail(scope, machine, sessionId, new HistoryChunkToolDetail(
                detail.ItemId, summary, detail.Input, detail.Output, detail.Diff, detail.Path, outputBytes, diffBytes));
        }
        UpsertCoverage(scope, machine, routeMachine, sessionId, lowSeq, highSeq, highSeq ?? 0,
            rows.Count, totalBytes, totalBytes, startComplete: true, downloadComplete: true, nowMs);
    }

    /// <summary>
    /// Guarantees assistant message rows cached locally carry pre-parsed <see cref="SafeMarkdown"/> blocks so the UI
    /// never parses Markdown and cached rows never re-parse on read.
    /// </summary>
    internal static string EnsureMarkdownBlocks(string kind, JsonElement payload)
    {
        if (kind == RowKind.Message
            && payload.ValueKind == JsonValueKind.Object
            && (!payload.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            && payload.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
        {
            var text = textProp.GetString() ?? "";
            return JsonSerializer.Serialize(new MessagePayload(SafeMarkdown.Parse(text), text), RowJsonContext.Rows.MessagePayload);
        }
        if (kind == RowKind.Delta
            && payload.ValueKind == JsonValueKind.Object
            && (!payload.TryGetProperty("blocks", out var deltaBlocks) || deltaBlocks.ValueKind != JsonValueKind.Array)
            && payload.TryGetProperty("text", out var deltaText) && deltaText.ValueKind == JsonValueKind.String)
        {
            var text = deltaText.GetString() ?? "";
            var from = payload.TryGetProperty("from", out var fromProp) && fromProp.TryGetInt32(out var idx) ? idx : 0;
            return JsonSerializer.Serialize(new DeltaPayload(from, SafeMarkdown.Parse(text), text), RowJsonContext.Rows.DeltaPayload);
        }
        return payload.GetRawText();
    }

    private static void UpsertRow(IWriteScope scope, string machine, string sessionId, long seq, string? runId,
        string? itemId, string kind, string payloadJson, long createdAt)
    {
        scope.Execute("""
            INSERT INTO remote_rows(machine, session_id, seq, run_id, item_id, kind, payload, created_at)
            VALUES ($machine, $session, $seq, $run, $item, $kind, $payload, $at)
            ON CONFLICT(machine, session_id, seq) DO UPDATE SET
              run_id = excluded.run_id, item_id = excluded.item_id, kind = excluded.kind,
              payload = excluded.payload, created_at = excluded.created_at;
            """, new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$seq", seq),
            new SqlArg("$run", runId), new SqlArg("$item", itemId), new SqlArg("$kind", kind),
            new SqlArg("$payload", payloadJson), new SqlArg("$at", createdAt));
        if (kind == RowKind.Message && itemId is not null)
            scope.Execute("DELETE FROM remote_rows WHERE machine = $machine AND session_id = $session AND item_id = $item AND kind = 'delta';",
                new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$item", itemId));
    }

    private static void UpsertToolDetail(IWriteScope scope, string machine, string sessionId, HistoryChunkToolDetail detail)
    {
        var terminalsJson = detail.Terminals is { Count: > 0 }
            ? JsonSerializer.Serialize(detail.Terminals, RowJsonContext.Rows.IReadOnlyListToolTerminalState)
            : null;
        scope.Execute("""
            INSERT INTO remote_tool_details(machine, session_id, item_id, summary, input, output, diff, path,
              output_bytes, diff_bytes, output_truncated, terminals_json)
            VALUES ($machine, $session, $item, $summary, $input, $output, $diff, $path,
              $output_bytes, $diff_bytes, $truncated, $terminals)
            ON CONFLICT(machine, session_id, item_id) DO UPDATE SET
              summary = COALESCE(excluded.summary, summary),
              input = COALESCE(excluded.input, input),
              output = COALESCE(excluded.output, output),
              diff = COALESCE(excluded.diff, diff),
              path = COALESCE(excluded.path, path),
              output_bytes = CASE WHEN excluded.output_bytes > 0 THEN excluded.output_bytes ELSE output_bytes END,
              diff_bytes = CASE WHEN excluded.diff_bytes > 0 THEN excluded.diff_bytes ELSE diff_bytes END,
              output_truncated = excluded.output_truncated,
              terminals_json = COALESCE(excluded.terminals_json, terminals_json);
            """, new SqlArg("$machine", machine), new SqlArg("$session", sessionId), new SqlArg("$item", detail.ItemId),
            new SqlArg("$summary", detail.Summary), new SqlArg("$input", detail.Input), new SqlArg("$output", detail.Output),
            new SqlArg("$diff", detail.Diff), new SqlArg("$path", detail.Path), new SqlArg("$output_bytes", detail.OutputBytes),
            new SqlArg("$diff_bytes", detail.DiffBytes), new SqlArg("$truncated", detail.OutputTruncated ? 1 : 0),
            new SqlArg("$terminals", terminalsJson));
    }

    private static void UpsertCoverage(IWriteScope scope, string machine, string routeMachine, string sessionId,
        long? lowSeq, long? highSeq, long remoteHighSeq, long rowCount, long totalBytes, long coveredBytes,
        bool startComplete, bool downloadComplete, long nowMs)
    {
        scope.Execute("""
            INSERT INTO remote_history(machine, route_machine, session_id, low_seq, high_seq, remote_high_seq,
              row_count, total_bytes, covered_bytes, start_complete, download_complete, updated_at)
            VALUES ($machine, $route, $session, $low, $high, $remote_high, $rows, $total, $covered, $start, $done, $at)
            ON CONFLICT(machine, session_id) DO UPDATE SET
              route_machine = excluded.route_machine,
              low_seq = excluded.low_seq,
              high_seq = excluded.high_seq,
              remote_high_seq = excluded.remote_high_seq,
              row_count = excluded.row_count,
              total_bytes = excluded.total_bytes,
              covered_bytes = excluded.covered_bytes,
              start_complete = excluded.start_complete,
              download_complete = excluded.download_complete,
              updated_at = excluded.updated_at;
            """, new SqlArg("$machine", machine), new SqlArg("$route", routeMachine), new SqlArg("$session", sessionId),
            new SqlArg("$low", lowSeq), new SqlArg("$high", highSeq), new SqlArg("$remote_high", remoteHighSeq),
            new SqlArg("$rows", rowCount), new SqlArg("$total", totalBytes), new SqlArg("$covered", coveredBytes),
            new SqlArg("$start", startComplete ? 1 : 0), new SqlArg("$done", downloadComplete ? 1 : 0), new SqlArg("$at", nowMs));
    }

    private static RemoteHistoryCoverage? ReadCoverage(IReadScope scope, string machine, string sessionId) =>
        scope.QueryFirst("""
            SELECT machine, route_machine, session_id, low_seq, high_seq, remote_high_seq, row_count,
                   total_bytes, covered_bytes, start_complete, download_complete
            FROM remote_history WHERE machine = $machine AND session_id = $session;
            """, ReadCoverage, new SqlArg("$machine", machine), new SqlArg("$session", sessionId));

    private static RemoteHistoryCoverage ReadCoverage(IRow row) => new(
        row.Text(0),
        row.Text(1),
        row.Text(2),
        row.IsNull(3) ? null : row.Long(3),
        row.IsNull(4) ? null : row.Long(4),
        row.Long(5),
        row.Long(6),
        row.Long(7),
        row.Long(8),
        row.Long(9) != 0,
        row.Long(10) != 0);

    private static StoredToolCall ReadToolDetail(IRow row)
    {
        var terminalsJson = Text(row, 8);
        var terminals = terminalsJson is null
            ? null
            : JsonSerializer.Deserialize(terminalsJson, RowJsonContext.Rows.IReadOnlyListToolTerminalState);
        return new StoredToolCall(
            Text(row, 0), Text(row, 1), Text(row, 2), Text(row, 3), Text(row, 4),
            row.Long(5), row.Long(6), row.Long(7) != 0, terminals);
    }

    private static string? Text(IRow row, int column) => row.IsNull(column) ? null : row.Text(column);
    private static long? MinNullable(long? a, long? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
    private static long? MaxNullable(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

using System.Text.Json;
using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows.Context;
using Assembly.Application.Features.Chat.Rows.Markdown;
using Assembly.Domain.Markdown;
using Assembly.Domain.Rows;

namespace Assembly.Application.Features.Chat.Rows;

/// <summary>
/// The rows, in SQLite. One writer. A batch's rows get the session's next seqs and are committed in one
/// transaction with their tool details, and the saved rows come back to be pushed as they are. A message's
/// deltas are deleted in the transaction that saves its message row, so seqs can have gaps; next_seq never
/// goes back, and each row sent out carries the seq before it.
/// </summary>
public sealed partial class RowStore
{
    /// <summary>The row format. Two machines copy rows between them only when theirs match. 5: positive user delivery acknowledgments.</summary>
    public const int FormatVersion = 5;

    /// <summary>Default UTF-8 byte budget for one conversation page (512 KB, matching old app byte-budget paging).</summary>
    public const int DefaultPageBytes = 512 * 1024;

    /// <summary>Hard ceiling on a single page's wire JSON so rows/page stays safely inside the 4 MB socket frame limit.</summary>
    public const int MaxPageBytes = 3 * 1024 * 1024;

    private const string Columns = "session_id, seq, run_id, item_id, kind, payload, created_at";

    private readonly IAppDatabase _db;
    private readonly IAtomicWriter _writer;

    private RowStore(IAppDatabase db, IAtomicWriter writer)
    {
        _db = db;
        _writer = writer;
    }

    public static RowStore Open(IAppDatabase db)
    {
        db.Writer.Write("rows.schema", scope =>
        {
            Schema.RenameOldNames(scope);
            scope.Execute(Schema.Create);
            MigrateTerminalDetails(scope);
            scope.Execute("""
                CREATE INDEX IF NOT EXISTS rows_user_client ON rows(session_id,json_extract(payload,'$.clientId'),seq DESC)
                WHERE kind='user' AND item_id IS NULL;
                CREATE INDEX IF NOT EXISTS rows_auth_terminal ON rows(session_id,run_id,json_extract(payload,'$.authFailure.delivery.effectId'),seq)
                WHERE kind='turn' AND json_type(payload,'$.authFailure')='object';
                """);
            // Version 1 kept every delta: delete the finished messages' deltas it left, once. A newer version's
            // database is left as it is, version included.
            if (scope.QueryFirst("PRAGMA user_version;", row => row.Long(0)) < FormatVersion)
            {
                scope.Execute(
                    """
                    DELETE FROM rows WHERE kind = 'delta' AND EXISTS (SELECT 1 FROM rows m INDEXED BY rows_item
                      WHERE m.session_id = rows.session_id AND m.item_id = rows.item_id AND m.kind = 'message');
                    """);
                scope.Execute($"PRAGMA user_version = {FormatVersion};");
            }

            return 0;
        });
        return new RowStore(db, db.Writer);
    }

    public int StoredFormatVersion => (int)_db.QueryFirst("PRAGMA user_version;", row => row.Long(0), CancellationToken.None);

    /// <summary>Native cards at one persisted parent highwater, with an opaque source-bound continuation.</summary>
    public SubagentPage Subagents(string session, string? after, int limit, CancellationToken ct, ExpectedSource? source = null)
    {
        ct.ThrowIfCancellationRequested();
        limit = Math.Clamp(limit, 1, SubagentPage.MaxLimit);
        using var snapshot = _db.OpenSnapshot(ct);
        var highwater = snapshot.QueryFirst("SELECT next_seq-1 FROM sessions WHERE session_id=$session",
            row => row.Long(0), new SqlArg("$session", session));
        var cursor = after is null ? null : SubagentCursor.Read(after, session, source);
        var cut = cursor?.Cut ?? highwater;
        if (cut > highwater) throw new CallFailed("The subagent history changed.", "source_changed");
        // Materialize only limit+1 candidates in SQL. Bound text as bytes before crossing into managed memory;
        // identity fields remain complete or explicitly refuse. BLOB prefixes preserve embedded NUL text.
        var rows = snapshot.Query("""
            WITH selected AS MATERIALIZED (
                SELECT r.rowid row_key,r.item_id,r.seq FROM rows r
                WHERE r.session_id=$session AND r.kind='subagent' AND r.item_id IS NOT NULL
                  AND r.seq<=$cut
                  AND ($after IS NULL OR r.item_id COLLATE BINARY>$after)
                  AND NOT EXISTS(SELECT 1 FROM rows newer WHERE newer.session_id=r.session_id
                    AND newer.kind='subagent' AND newer.item_id=r.item_id AND newer.seq>r.seq AND newer.seq<=$cut)
                  AND json_extract(r.payload,'$.helper') IS NOT 1
                ORDER BY r.item_id COLLATE BINARY LIMIT $limit
            ), projected AS (
                SELECT selected.item_id,selected.seq,r.payload,
                    length(CAST(selected.item_id AS BLOB))+
                    COALESCE(length(CAST(json_extract(payload,'$.sessionId') AS BLOB)),0)+
                    COALESCE(length(CAST(json_extract(payload,'$.state') AS BLOB)),0)+
                    COALESCE(length(CAST(json_extract(payload,'$.stopReason') AS BLOB)),0)+
                    COALESCE(length(CAST(json_extract(payload,'$.toolCallId') AS BLOB)),0)>$item_cap too_large
                FROM selected JOIN rows r ON r.rowid=selected.row_key
            )
            SELECT too_large,CASE WHEN NOT too_large THEN item_id END,seq,
                CASE WHEN NOT too_large THEN json_extract(payload,'$.sessionId') END,
                CASE WHEN json_type(payload,'$.title')='text' THEN COALESCE(substr(CAST(json_extract(payload,'$.title') AS BLOB),1,$preview+1), X'') END,
                CASE WHEN json_type(payload,'$.description')='text' THEN COALESCE(substr(CAST(json_extract(payload,'$.description') AS BLOB),1,$preview+1), X'') END,
                CASE WHEN NOT too_large THEN json_extract(payload,'$.state') END,
                CASE WHEN NOT too_large THEN json_extract(payload,'$.stopReason') END,
                CASE WHEN json_type(payload,'$.error')='text' THEN COALESCE(substr(CAST(json_extract(payload,'$.error') AS BLOB),1,$preview+1), X'') END,
                CASE WHEN NOT too_large THEN json_extract(payload,'$.toolCallId') END,
                json_type(payload,'$.canStop')='true' FROM projected
            ORDER BY item_id COLLATE BINARY
            """, r =>
            {
                if (r.Long(0) != 0) return (Large: true, Item: (SubagentDisplay?)null);
                return (Large: false, Item: (SubagentDisplay?)new SubagentDisplay(r.Text(1), r.Long(2),
                    r.IsNull(3) ? null! : r.Text(3), SubagentPreview(r, 4) ?? "", SubagentPreview(r, 5),
                    r.IsNull(6) ? "unknown" : r.Text(6), Text(r, 7), SubagentPreview(r, 8), Text(r, 9), !r.IsNull(10) && r.Long(10) != 0));
            },
            new SqlArg("$session", session), new SqlArg("$after", cursor?.After), new SqlArg("$cut", cut), new SqlArg("$limit", limit + 1),
            new SqlArg("$preview", SubagentPage.PreviewBytes), new SqlArg("$item_cap", SubagentPage.ItemMaxBytes));
        List<SubagentDisplay> items = [];
        var itemBytes = 0;
        string? next = null;
        for (var index = 0; index < rows.Count && index < limit; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[index];
            if (row.Large) throw SubagentTooLarge();
            var item = row.Item!;
            if (item.SessionId is null || item.Title is null || item.State is null)
                throw new CallFailed("invalid subagent display", "bad_args");
            var size = JsonSerializer.SerializeToUtf8Bytes(item, RowJsonContext.Rows.SubagentDisplay).Length;
            if (size > SubagentPage.ItemMaxBytes) throw SubagentTooLarge();
            var candidateNext = index + 1 < rows.Count ? SubagentCursor.Write(session, source, cut, item.ItemId) : null;
            var envelope = JsonSerializer.SerializeToUtf8Bytes(new SubagentPage([], candidateNext), RowJsonContext.Rows.SubagentPage).Length;
            // A pinned remote rebinds only the source tuple. Reserve its bounded token space here too.
            if (candidateNext is not null) envelope += SubagentCursor.MaxChars - candidateNext.Length;
            if (envelope + itemBytes + size + items.Count > SubagentPage.MaxBytes)
            {
                if (items.Count == 0) throw SubagentTooLarge();
                break; // next already names the last included item; the unconsumed card is retried next page.
            }
            items.Add(item);
            itemBytes += size;
            next = candidateNext;
        }
        ct.ThrowIfCancellationRequested();
        return new SubagentPage(items, next);
    }

    private static CallFailed SubagentTooLarge() => new("subagent display item exceeds its byte limit", "subagent_too_large");

    private static string? SubagentPreview(IRow row, int column)
    {
        if (row.IsNull(column)) return null;
        var bytes = row.Blob(column);
        var count = Math.Min(bytes.Length, SubagentPage.PreviewBytes);
        // The one lookahead byte distinguishes a complete prefix from the middle of a UTF-8 scalar.
        if (count < bytes.Length)
            while (count > 0 && (bytes[count] & 0xc0) == 0x80) count--;
        return Encoding.UTF8.GetString(bytes, 0, count);
    }

    /// <summary>Saves the batch for the session and returns its rows as saved, in seq order.</summary>
    public IReadOnlyList<StoredRow> Commit(string sessionId, RowBatch batch, Action<IWriteScope>? observe = null)
        => CommitCore(sessionId, batch, observe, null);

    public IReadOnlyList<StoredRow> CommitRecovered(RecoveredChatTurn recovered, RowBatch batch, Action<IWriteScope>? observe) =>
        CommitCore(recovered.SessionId, batch, observe, recovered);

    private IReadOnlyList<StoredRow> CommitCore(string sessionId, RowBatch batch, Action<IWriteScope>? observe, RecoveredChatTurn? recovered)
    {
        if (batch.IsEmpty && observe is null)
            return [];

        return _writer.Write("rows.commit", scope =>
        {
            if (recovered is not null && !RecoveryCurrent(scope, recovered)) return (IReadOnlyList<StoredRow>)[];
            if (batch.IsEmpty)
            {
                observe?.Invoke(scope);
                return (IReadOnlyList<StoredRow>)[];
            }
            scope.Execute("INSERT INTO sessions(session_id, next_seq) VALUES ($session, 1) ON CONFLICT DO NOTHING;", new SqlArg("$session", sessionId));
            var seq = NextSeq(scope, sessionId);

            var saved = new List<StoredRow>(batch.Rows.Count);
            foreach (var terminal in batch.Terminals)
                UpsertTerminal(scope, sessionId, terminal);
            foreach (var detail in batch.Details)
                UpsertToolDetail(scope, sessionId, detail);
            foreach (var row in batch.Rows)
            {
                scope.Execute(
                    "INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at) VALUES ($session, $seq, $run, $item, $kind, $payload, $at);",
                    new SqlArg("$session", sessionId), new SqlArg("$seq", seq), new SqlArg("$run", row.RunId), new SqlArg("$item", row.ItemId), new SqlArg("$kind", row.Kind),
                    new SqlArg("$payload", row.Payload.GetRawText()), new SqlArg("$at", row.CreatedAt));
                DeleteDeltasOfFinished(scope, sessionId, row.ItemId, row.Kind);
                saved.Add(new StoredRow(sessionId, seq, row.RunId, row.ItemId, row.Kind, row.Payload, row.CreatedAt, PrevSeq: seq - 1));
                seq++;
            }

            scope.Execute("UPDATE sessions SET next_seq = $seq WHERE session_id = $session;", new SqlArg("$session", sessionId), new SqlArg("$seq", seq));
            observe?.Invoke(scope);
            return (IReadOnlyList<StoredRow>)saved;
        });
    }

    /// <summary>
    /// Saves a row another machine committed, under its seq, if its <c>PrevSeq</c> is this session's last seq.
    /// False for a row already here or one past rows this machine missed; the copier then asks again from
    /// <see cref="LastSeq"/>.
    /// </summary>
    public bool Copy(StoredRow row) =>
        _writer.Write("rows.copy", scope =>
        {
            // A session with no rows here yet starts at seq 1. A row that doesn't follow on writes nothing.
            var next = Math.Max(NextSeq(scope, row.SessionId), 1);
            if (row.PrevSeq != next - 1 || row.Seq < next)
                return false;

            scope.Execute("INSERT INTO sessions(session_id, next_seq) VALUES ($session, 1) ON CONFLICT DO NOTHING;", new SqlArg("$session", row.SessionId));

            scope.Execute(
                "INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at) VALUES ($session, $seq, $run, $item, $kind, $payload, $at);",
                new SqlArg("$session", row.SessionId), new SqlArg("$seq", row.Seq), new SqlArg("$run", row.RunId), new SqlArg("$item", row.ItemId), new SqlArg("$kind", row.Kind),
                new SqlArg("$payload", row.Payload.GetRawText()), new SqlArg("$at", row.CreatedAt));
            DeleteDeltasOfFinished(scope, row.SessionId, row.ItemId, row.Kind);
            scope.Execute("UPDATE sessions SET next_seq = $seq WHERE session_id = $session;", new SqlArg("$session", row.SessionId), new SqlArg("$seq", row.Seq + 1));
            return true;
        });

    /// <summary>The session's newest seq here, or 0 if it has no rows.</summary>
    public long LastSeq(string sessionId) =>
        _db.QueryFirst("SELECT next_seq - 1 FROM sessions WHERE session_id = $session;", row => row.Long(0), CancellationToken.None,
            new SqlArg("$session", sessionId));

    /// <summary>Saves a tool call's detail fetched from the machine that ran it.</summary>
    public void SaveToolDetail(string sessionId, ToolDetail detail) =>
        _writer.Write("rows.tool_detail", scope => UpsertToolDetail(scope, sessionId, detail));

    /// <summary>
    /// Every row with seq above <paramref name="after"/>, in seq order. This is how a copy catches up. The first
    /// row's <c>PrevSeq</c> is <paramref name="after"/>, since nothing is kept between them. At most
    /// <paramref name="limit"/> of them, or all with -1.
    /// </summary>
    public IReadOnlyList<StoredRow> RowsAfter(string sessionId, long after, int limit = -1)
    {
        var prev = after;
        return Query($"SELECT {Columns} FROM rows WHERE session_id = $session AND seq > $after ORDER BY seq LIMIT $limit;", reader =>
        {
            var row = ReadRow(reader) with { PrevSeq = prev };
            prev = row.Seq;
            return row;
        }, new SqlArg("$session", sessionId), new SqlArg("$after", after), new SqlArg("$limit", limit));
    }

    /// <summary>
    /// The newest items that start below <paramref name="before"/> within <paramref name="limit"/> items and
    /// <paramref name="maxBytes"/> wire bytes, each in its newest form. An item's rows never split across pages,
    /// and at least one item is returned even when it alone exceeds the byte budget.
    /// </summary>
    public RowPage PageBefore(string sessionId, long before, int limit, CancellationToken cancel = default) =>
        PageBefore(sessionId, before, limit, null, cancel);

    public RowPage PageBefore(string sessionId, long before, int limit, int? maxBytes, CancellationToken cancel = default)
    {
        var picked = 0L;
        var rows = _db.Query(Schema.PageBefore, reader =>
        {
            picked = reader.Long(9);
            var row = ReadRow(reader) with { FirstSeq = reader.Long(7) };
            // A message still streaming comes back as one delta that draws all of its text.
            return reader.IsNull(8) ? row : row with { Payload = WholeDelta(reader.Text(8)) };
        }, cancel, new SqlArg("$session", sessionId), new SqlArg("$before", before), new SqlArg("$limit", limit));

        return ApplyByteBudget(rows, picked, limit, maxBytes);
    }

    internal static RowPage ApplyByteBudget(IReadOnlyList<StoredRow> candidateRows, long pickedItems, int limit, int? maxBytes)
    {
        var hasBefore = pickedItems > limit;
        IReadOnlyList<StoredRow> trimmed = candidateRows;
        if (hasBefore && candidateRows.Count > 0)
        {
            var oldestSentinel = candidateRows[0].FirstSeq;
            trimmed = candidateRows.Where(row => row.FirstSeq != oldestSentinel).ToList();
        }
        if (trimmed.Count == 0)
            return new RowPage([], hasBefore, null, 0);

        var budget = maxBytes is > 0 ? Math.Clamp(maxBytes.Value, 1, MaxPageBytes) : int.MaxValue;
        var totalBytes = 0;
        var includedItems = 0;
        var startIndex = trimmed.Count;

        // Walk newest item to oldest item so the page stays anchored at the requested `before` edge
        // and never splits a multi-row item across pages.
        var index = trimmed.Count - 1;
        while (index >= 0)
        {
            var itemFirstSeq = trimmed[index].FirstSeq;
            var groupStart = index;
            var groupBytes = 0;
            while (groupStart >= 0 && trimmed[groupStart].FirstSeq == itemFirstSeq)
            {
                groupBytes += Encoding.UTF8.GetByteCount(RowWire.ToJson(trimmed[groupStart])) + 1;
                groupStart--;
            }
            var itemBegin = groupStart + 1;

            if (includedItems > 0 && totalBytes + groupBytes > budget)
            {
                hasBefore = true;
                break;
            }
            totalBytes += groupBytes;
            includedItems++;
            startIndex = itemBegin;
            index = groupStart;
        }

        var kept = startIndex == 0 ? trimmed : trimmed.Skip(startIndex).ToList();
        return new RowPage(kept, hasBefore, kept.Count > 0 ? kept[0].FirstSeq : null, totalBytes);
    }

    /// <summary>Runs whose newest turn row is still <c>started</c>: the backend stopped while they ran.</summary>
    public IReadOnlyList<(string SessionId, string RunId)> UnfinishedRuns() =>
        Query(
            """
            SELECT r.session_id, r.run_id FROM rows r
            WHERE r.kind = 'turn' AND r.run_id IS NOT NULL AND json_extract(r.payload, '$.state') = 'started'
              AND NOT EXISTS (SELECT 1 FROM rows e WHERE e.session_id = r.session_id AND e.run_id = r.run_id AND e.kind = 'turn' AND e.seq > r.seq)
            ORDER BY r.session_id, r.seq;
            """,
            reader => (reader.Text(0), reader.Text(1)));

    /// <summary>
    /// Background tasks or subagents (by <paramref name="kind"/>) whose newest row says they're at work: the backend
    /// stopped while they ran.
    /// </summary>
    public IReadOnlyList<StoredRow> RunningItems(string kind) =>
        Query(
            $"""
            SELECT {Columns} FROM rows r
            WHERE r.kind = $kind AND json_extract(r.payload, '$.state') IN ('running', 'requires_action')
              AND NOT EXISTS (SELECT 1 FROM rows e WHERE e.session_id = r.session_id AND e.item_id = r.item_id AND e.kind = $kind AND e.seq > r.seq)
            ORDER BY r.session_id, r.seq;
            """,
            reader => ReadRow(reader), new SqlArg("$kind", kind));

    /// <summary>
    /// For <see cref="SessionSummaries"/>, every session's newest turn row and the newest row of each of its asks, tasks
    /// and subagents, in session and seq order.
    /// </summary>
    public IReadOnlyList<StoredRow> SummaryRows() => Query(Schema.SummaryRows, reader => ReadRow(reader));

    /// <summary>For <see cref="SessionSummaries"/>, the seq of the session's newest turn row that ended a turn, or 0.</summary>
    public long LastTurnEnd(string sessionId) =>
        Query(Schema.LastTurnEnd, reader => reader.Long(0), new SqlArg("$session", sessionId)).FirstOrDefault();

    /// <summary>The run of the session's newest turn row if that row says <c>started</c>, else null.</summary>
    public string? OpenRun(string sessionId) =>
        Query(
            """
            SELECT run_id, json_extract(payload, '$.state') FROM rows WHERE session_id = $session AND kind = 'turn'
            ORDER BY seq DESC LIMIT 1;
            """,
            reader => reader.Text(1) == "started" ? Text(reader, 0) : null, new SqlArg("$session", sessionId)).FirstOrDefault();

    /// <summary>The run and text of the session's newest user row sent with <paramref name="clientId"/>, or null.</summary>
    public (string? RunId, string Text)? UserRowOfClient(string sessionId, string clientId) =>
        Query(Schema.UserRowOfClient, reader => ((string? RunId, string Text)?)(Text(reader, 0), reader.Text(1)),
            new SqlArg("$session", sessionId), new SqlArg("$client", clientId)).FirstOrDefault();

    /// <summary>Whether the run has a turn row that ends it.</summary>
    public bool RunEnded(string sessionId, string runId) =>
        _db.QueryFirst(
            """
            SELECT EXISTS (SELECT 1 FROM rows WHERE session_id = $session AND run_id = $run AND kind = 'turn'
                           AND json_extract(payload, '$.state') <> 'started');
            """,
            row => row.Long(0), CancellationToken.None, new SqlArg("$session", sessionId), new SqlArg("$run", runId)) == 1;

    /// <summary>The session a run belongs to, or null if no row has it.</summary>
    public string? SessionOfRun(string runId) =>
        Query("SELECT session_id FROM rows WHERE run_id = $run LIMIT 1;", reader => reader.Text(0), new SqlArg("$run", runId)).FirstOrDefault();

    /// <summary>Every row of one run, in seq order.</summary>
    public IReadOnlyList<StoredRow> RunRows(string sessionId, string runId) =>
        Query($"SELECT {Columns} FROM rows WHERE session_id = $session AND run_id = $run ORDER BY seq;",
            reader => ReadRow(reader), new SqlArg("$session", sessionId), new SqlArg("$run", runId));

    /// <summary>The run's first message row after seq <paramref name="after"/>, or null when there's none.</summary>
    public StoredRow? RunMessageAfter(string sessionId, string runId, long after) =>
        Query($"SELECT {Columns} FROM rows WHERE session_id = $session AND run_id = $run AND kind = 'message' AND seq > $after ORDER BY seq LIMIT 1;",
            reader => ReadRow(reader), new SqlArg("$session", sessionId), new SqlArg("$run", runId), new SqlArg("$after", after)).FirstOrDefault();

    public StoredToolCall? ToolCall(string sessionId, string itemId) =>
        ReadToolCall(sessionId, itemId, int.MaxValue, int.MaxValue, CancellationToken.None);

    public StoredToolCall? ToolCallPrefix(string sessionId, string itemId, int outputMaxBytes, int diffMaxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = new RowsFeature.RawToolArgs(sessionId, itemId, outputMaxBytes, diffMaxBytes);
        return ReadToolCall(sessionId, itemId, outputMaxBytes, diffMaxBytes, ct);
    }

    /// <summary>
    /// What the session named, newest first (<c>rows/files</c>): reads, edits, deletes, moves and shell calls by each call's
    /// newest row, and prompts. Each call or prompt counts once, a failed call adds no lines, and a path that only shell or
    /// prompt text named must still exist, when a <paramref name="probe"/> and a <paramref name="folder"/> say which disk.
    /// A call's lines come from <c>files</c> when it has them, so its <c>path</c> then lists with none of its own.
    /// </summary>
    public IReadOnlyList<FileTouched> FilesTouched(string sessionId, CancellationToken cancellationToken, string? folder = null, string? home = null, IPathProbe? probe = null)
    {
        var upto = LastSeq(sessionId);
        return TouchedFiles.Read((limit, offset) => FilesTouchedPage(sessionId, folder, home, upto, limit, offset, cancellationToken), folder, probe, cancellationToken);
    }

    // Every page reads rows up to the same seq, so a call written mid-read can't move a path between pages. ~/ expands
    // before the folder is stripped and before grouping, so ~/a, /home/x/a and a can be one file. substr, not LIKE, so a
    // folder with _ or % in its name still matches. calls is materialized so the tool rows are scanned once a page. Each
    // group returns its distinct call ids (a call's item id, a prompt's seq) so spellings merged later count a call once.
    internal IReadOnlyList<TouchedRow> FilesTouchedPage(string sessionId, string? folder, string? home, long upto, int limit, int offset, CancellationToken cancellationToken) =>
        _db.Query(
            """
            WITH calls AS MATERIALIZED (
              SELECT r.seq, r.item_id, r.payload, json_extract(r.payload, '$.kind') AS kind,
                     json_extract(r.payload, '$.state') AS state
              FROM rows r
              WHERE r.session_id = $session AND r.kind = 'tool' AND r.seq <= $upto
                AND json_extract(r.payload, '$.kind') IN ('read', 'edit', 'delete', 'move', 'execute')
                AND NOT EXISTS (SELECT 1 FROM rows l WHERE l.session_id = r.session_id AND l.item_id = r.item_id AND l.kind = 'tool'
                                AND l.seq > r.seq AND l.seq <= $upto)),
            mentions AS (
              SELECT c.seq, c.item_id AS call, json_extract(f.value, '$.path') AS path,
                     CASE WHEN c.state = 'failed' THEN 0 ELSE COALESCE(json_extract(f.value, '$.added'), 0) END AS added,
                     CASE WHEN c.state = 'failed' THEN 0 ELSE COALESCE(json_extract(f.value, '$.removed'), 0) END AS removed,
                     0 AS candidate, NULL AS name
              FROM calls c, json_each(c.payload, '$.files') f WHERE c.kind <> 'execute'
              UNION ALL
              SELECT c.seq, c.item_id, json_extract(c.payload, '$.path'),
                     CASE WHEN c.state = 'failed' OR json_extract(c.payload, '$.files') IS NOT NULL THEN 0 ELSE COALESCE(json_extract(c.payload, '$.added'), 0) END,
                     CASE WHEN c.state = 'failed' OR json_extract(c.payload, '$.files') IS NOT NULL THEN 0 ELSE COALESCE(json_extract(c.payload, '$.removed'), 0) END,
                     0, NULL
              FROM calls c WHERE c.kind <> 'execute'
              UNION ALL
              SELECT c.seq, c.item_id, n.value, 0, 0, c.kind = 'execute', NULL
              FROM calls c, json_each(c.payload, '$.named') n
              UNION ALL
              SELECT u.seq, u.seq, n.value, 0, 0, 1, NULL
              FROM rows u, json_each(u.payload, '$.named') n WHERE u.session_id = $session AND u.kind = 'user' AND u.seq <= $upto
              UNION ALL
              SELECT u.seq, u.seq, json_extract(a.value, '$.path'), 0, 0, 0, json_extract(a.value, '$.name')
              FROM rows u, json_each(u.payload, '$.attached') a WHERE u.session_id = $session AND u.kind = 'user' AND u.seq <= $upto),
            homed AS (
              SELECT seq, call, added, removed, candidate, name,
                     CASE WHEN $home IS NOT NULL AND substr(path, 1, 2) = '~/' THEN $home || substr(path, 2) ELSE path END AS path
              FROM mentions WHERE path IS NOT NULL),
            named AS (
              SELECT seq, call, added, removed, candidate, name,
                     CASE WHEN $folder IS NOT NULL AND substr(path, 1, length($folder) + 1) = $folder || '/'
                          THEN substr(path, length($folder) + 2) ELSE path END AS path
              FROM homed)
            SELECT path, SUM(added), SUM(removed), json_group_array(DISTINCT call), MAX(seq), MIN(candidate), MAX(name)
            FROM named
            WHERE $folder IS NULL OR path <> $folder
            GROUP BY path ORDER BY 5 DESC, 1 LIMIT $limit OFFSET $offset;
            """,
            reader => new TouchedRow(reader.Text(0), reader.Long(1), reader.Long(2), CallIds(reader.Text(3)), reader.Long(4), reader.Long(5) == 1, reader.IsNull(6) ? null : reader.Text(6)),
            cancellationToken, new SqlArg("$session", sessionId), new SqlArg("$folder", folder), new SqlArg("$home", home),
            new SqlArg("$upto", upto), new SqlArg("$limit", limit), new SqlArg("$offset", offset));

    // Raw JSON text keeps a call's item id ("41") and a prompt's seq (41) apart.
    private static string[] CallIds(string json)
    {
        using var ids = JsonDocument.Parse(json);
        return ids.RootElement.EnumerateArray().Select(id => id.GetRawText()).ToArray();
    }

    /// <summary>
    /// The session's token total (<c>rows/tokens</c>): the sum of what each turn reported at its end, since a provider's
    /// total restarts every turn. Null when no turn reported one; a cancelled turn's zeros aren't stored.
    /// </summary>
    public long? SessionTokens(string sessionId, CancellationToken cancellationToken) =>
        _db.Query(
            """
            SELECT SUM(json_extract(payload, '$.totalTokens')) FROM rows
            WHERE session_id = $session AND item_id IS NULL AND kind = 'stats' AND json_extract(payload, '$.totalTokens') > 0;
            """,
            reader => reader.IsNull(0) ? (long?)null : reader.Long(0), cancellationToken,
            new SqlArg("$session", sessionId)).FirstOrDefault();

    /// <summary>
    /// The last <paramref name="tail"/> characters of the session's newest <paramref name="limit"/> prompts that may have
    /// attached images, newest first (<c>rows/attachments</c>). The composer puts an "Attached image:" line for each after
    /// the text, and they're the only record of the names; the window keeps only the trailing ones, so a prompt that just
    /// mentions the words lists nothing.
    /// </summary>
    public IReadOnlyList<string> Attachments(string sessionId, int limit, int tail, CancellationToken cancellationToken) =>
        _db.Query(
            """
            SELECT substr(text, -$tail)
            FROM (SELECT seq, json_extract(payload, '$.text') AS text FROM rows WHERE session_id = $session AND kind = 'user')
            WHERE instr(text, 'Attached image: ') > 0
            ORDER BY seq DESC
            LIMIT $limit;
            """,
            reader => reader.Text(0), cancellationToken, new SqlArg("$session", sessionId), new SqlArg("$limit", limit),
            new SqlArg("$tail", tail));

    private static long NextSeq(IWriteScope scope, string sessionId) =>
        scope.QueryFirst("SELECT next_seq FROM sessions WHERE session_id = $session;", row => row.Long(0),
            new SqlArg("$session", sessionId));

    /// <summary>A message row is the full form of its deltas, so they go once it's saved.</summary>
    private static void DeleteDeltasOfFinished(IWriteScope scope, string sessionId, string? itemId, string kind)
    {
        if (kind == RowKind.Message)
            scope.Execute("DELETE FROM rows WHERE session_id = $session AND item_id = $item AND kind = 'delta';", new SqlArg("$session", sessionId), new SqlArg("$item", itemId));
    }

    private static int UpsertToolDetail(IWriteScope scope, string sessionId, ToolDetail detail)
    {
        UpsertTerminalRefs(scope, sessionId, detail);
        return scope.Execute(
            """
            INSERT INTO tool_details(session_id, item_id, input, output, diff, path, output_source, acp_session_id)
            VALUES ($session, $item, $input, $output, $diff, $path, $source, $acp_session)
            ON CONFLICT (session_id, item_id) DO UPDATE SET
              input = CASE WHEN $replace THEN excluded.input ELSE COALESCE(excluded.input, input) END,
              output = CASE WHEN $replace THEN excluded.output ELSE COALESCE(excluded.output, output) END,
              diff = CASE WHEN $replace THEN excluded.diff ELSE COALESCE(excluded.diff, diff) END,
              path = CASE WHEN $replace THEN excluded.path ELSE COALESCE(excluded.path, path) END,
              output_source = CASE WHEN $replace THEN excluded.output_source ELSE COALESCE(excluded.output_source, output_source) END,
              acp_session_id = COALESCE(excluded.acp_session_id, tool_details.acp_session_id);
            """,
            new SqlArg("$session", sessionId), new SqlArg("$item", detail.ItemId), new SqlArg("$input", detail.Input), new SqlArg("$output", detail.Output),
            new SqlArg("$diff", detail.Diff), new SqlArg("$path", detail.Path), new SqlArg("$replace", detail.Replace ? 1 : 0),
            new SqlArg("$source", detail.OutputSource), new SqlArg("$acp_session", detail.AcpSessionId));
    }

    private static JsonElement WholeDelta(string text) =>
        JsonSerializer.SerializeToElement(new DeltaPayload(0, SafeMarkdown.Parse(text), text), RowJsonContext.Rows.DeltaPayload);

    private static StoredRow ReadRow(IRow reader)
    {
        using var payload = JsonDocument.Parse(reader.Text(5));
        return new StoredRow(reader.Text(0), reader.Long(1), Text(reader, 2), Text(reader, 3), reader.Text(4),
            payload.RootElement.Clone(), reader.Long(6));
    }

    private static string? Text(IRow reader, int column) => reader.IsNull(column) ? null : reader.Text(column);

    private List<T> Query<T>(string sql, Func<IRow, T> read, params SqlArg[] args) => _db.Query(sql, read, CancellationToken.None, args);
}

using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Usage;

internal sealed record UsageIndexedEvent(
    string Provider,
    string InstanceId,
    string SourceKind,
    string SourceKey,
    string SourceEventId,
    long OccurredAtMicros,
    string Model,
    string? ProjectId,
    string? WorkspaceId,
    string OwnedId,
    string? TurnId,
    string? WorkflowId,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens);

internal sealed record UsageSourceCursor(
    string Provider,
    string InstanceId,
    string SourceKind,
    string SourceKey,
    string FileIdentity,
    long ByteOffset,
    long UpdatedAtMicros,
    string? LastModel = null);

/// <summary>
/// SQL-backed usage analytics store over <c>engine_usage</c> (joined with <c>engine_session</c>) and
/// <c>usage_history_events</c> (incrementally indexed local transcripts). Every filter, grouping,
/// token rollup, and unpriced-cost calculation runs inside SQLite — never loading whole tables into C#.
/// </summary>
internal sealed partial class UsageHistoryStore
{
    private const int MaxRows = 200;
    private const int MaxOffset = 100_000;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS usage_history_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            provider TEXT NOT NULL,
            provider_instance_id TEXT NOT NULL,
            source_kind TEXT NOT NULL,
            source_key TEXT NOT NULL,
            source_event_id TEXT NOT NULL,
            occurred_at_micros INTEGER NOT NULL,
            model TEXT NOT NULL,
            project_id TEXT NULL,
            workspace_id TEXT NULL,
            owned_id TEXT NOT NULL,
            turn_id TEXT NULL,
            workflow_id TEXT NULL,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            reasoning_tokens INTEGER NOT NULL DEFAULT 0,
            reported_cost_micros INTEGER NULL,
            UNIQUE(provider, provider_instance_id, source_kind, source_event_id)
        );
        CREATE INDEX IF NOT EXISTS usage_history_events_time ON usage_history_events(occurred_at_micros);
        CREATE INDEX IF NOT EXISTS usage_history_events_provider_time ON usage_history_events(provider, occurred_at_micros);
        CREATE INDEX IF NOT EXISTS usage_history_events_owned ON usage_history_events(owned_id);

        CREATE TABLE IF NOT EXISTS usage_history_cursors (
            provider TEXT NOT NULL,
            provider_instance_id TEXT NOT NULL,
            source_kind TEXT NOT NULL,
            source_key TEXT NOT NULL,
            file_identity TEXT NOT NULL,
            byte_offset INTEGER NOT NULL,
            updated_at_micros INTEGER NOT NULL,
            last_model TEXT NULL,
            PRIMARY KEY(provider, provider_instance_id, source_kind, source_key)
        );

        CREATE TABLE IF NOT EXISTS usage_rates (
            model TEXT PRIMARY KEY,
            input_rate REAL NOT NULL,
            output_rate REAL NOT NULL,
            cache_read_rate REAL NOT NULL,
            cache_write_rate REAL NOT NULL
        );
        """;

    private const string NormalizedRateModelSql = """
        CASE
            WHEN lower(e.model) GLOB '*-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
                THEN substr(lower(e.model), 1, length(e.model) - 9)
            WHEN lower(e.model) GLOB '*-[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]'
                THEN substr(lower(e.model), 1, length(e.model) - 11)
            ELSE lower(e.model)
        END
        """;

    private static readonly (string Model, double In, double Out, double CacheRead, double CacheWrite)[] SeedRates =
    [
        ("gpt-5.6-sol", 5.0, 30.0, 0.5, 6.25),
        ("gpt-5.6-terra", 2.5, 15.0, 0.25, 3.125),
        ("gpt-5.6-luna", 1.0, 6.0, 0.1, 1.25),
        ("gpt-5.5", 5.0, 30.0, 0.5, 6.25),
        ("gpt-5.4", 2.5, 15.0, 0.25, 2.5),
        ("gpt-5.3-codex", 1.75, 14.0, 0.175, 1.75),
        ("gpt-5.2-codex", 1.75, 14.0, 0.175, 1.75),
        ("claude-opus-5", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4-8", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4.8", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4-7", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4.7", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4-6", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4.6", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4-5", 5.0, 25.0, 0.5, 6.25),
        ("claude-opus-4.5", 5.0, 25.0, 0.5, 6.25),
        ("claude-sonnet-5", 2.0, 10.0, 0.2, 2.5),
        ("claude-sonnet-4-6", 3.0, 15.0, 0.3, 3.75),
        ("claude-sonnet-4.6", 3.0, 15.0, 0.3, 3.75),
        ("claude-haiku-4-5", 1.0, 5.0, 0.1, 1.25),
        ("claude-haiku-4.5", 1.0, 5.0, 0.1, 1.25)
    ];

    private readonly IAppDatabase _db;

    public UsageHistoryStore(IAppDatabase db)
    {
        _db = db;
        _db.Writer.Write("usage.schema", scope =>
        {
            scope.Execute(SchemaSql);
            var hasLastModel = scope.Query(
                "PRAGMA table_info(usage_history_cursors)",
                row => row.Text(1))
                .Any(col => string.Equals(col, "last_model", StringComparison.OrdinalIgnoreCase));
            if (!hasLastModel)
                scope.Execute("ALTER TABLE usage_history_cursors ADD COLUMN last_model TEXT NULL;");
            foreach (var rate in SeedRates)
            {
                scope.Execute(
                    """
                    INSERT INTO usage_rates(model, input_rate, output_rate, cache_read_rate, cache_write_rate)
                    VALUES ($model, $in, $out, $cr, $cw)
                    ON CONFLICT(model) DO UPDATE SET
                        input_rate = excluded.input_rate,
                        output_rate = excluded.output_rate,
                        cache_read_rate = excluded.cache_read_rate,
                        cache_write_rate = excluded.cache_write_rate;
                    """,
                    new SqlArg("$model", rate.Model),
                    new SqlArg("$in", rate.In),
                    new SqlArg("$out", rate.Out),
                    new SqlArg("$cr", rate.CacheRead),
                    new SqlArg("$cw", rate.CacheWrite));
            }
            return 0;
        });
    }

    internal Dictionary<string, UsageSourceCursor> LoadCursors(CancellationToken ct)
    {
        var list = _db.Query(
            """
            SELECT provider, provider_instance_id, source_kind, source_key, file_identity, byte_offset, updated_at_micros, last_model
            FROM usage_history_cursors
            """,
            row => new UsageSourceCursor(
                row.Text(0),
                row.Text(1),
                row.Text(2),
                row.Text(3),
                row.Text(4),
                row.Long(5),
                row.Long(6),
                row.IsNull(7) ? null : row.Text(7)),
            ct);
        var map = new Dictionary<string, UsageSourceCursor>(list.Count, StringComparer.Ordinal);
        foreach (var item in list)
            map[CursorKey(item.Provider, item.InstanceId, item.SourceKind, item.SourceKey)] = item;
        return map;
    }

    internal static void WriteIndexedSource(IWriteScope scope, UsageSourceCursor cursor, IReadOnlyList<UsageIndexedEvent> events)
    {
        foreach (var e in events)
        {
            scope.Execute(
                """
                INSERT INTO usage_history_events(
                    provider, provider_instance_id, source_kind, source_key, source_event_id,
                    occurred_at_micros, model, project_id, workspace_id, owned_id, turn_id, workflow_id,
                    input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, reasoning_tokens)
                VALUES (
                    $provider, $instance, $kind, $sourceKey, $eventId,
                    $occurred, $model, $project, $workspace, $owned, $turn, $workflow,
                    $inTok, $outTok, $crTok, $cwTok, $rTok)
                ON CONFLICT(provider, provider_instance_id, source_kind, source_event_id) DO UPDATE SET
                    occurred_at_micros = excluded.occurred_at_micros,
                    model = excluded.model,
                    project_id = excluded.project_id,
                    workspace_id = excluded.workspace_id,
                    turn_id = excluded.turn_id,
                    workflow_id = excluded.workflow_id,
                    input_tokens = excluded.input_tokens,
                    output_tokens = excluded.output_tokens,
                    cache_read_tokens = excluded.cache_read_tokens,
                    cache_write_tokens = excluded.cache_write_tokens,
                    reasoning_tokens = excluded.reasoning_tokens;
                """,
                new SqlArg("$provider", e.Provider),
                new SqlArg("$instance", e.InstanceId),
                new SqlArg("$kind", e.SourceKind),
                new SqlArg("$sourceKey", e.SourceKey),
                new SqlArg("$eventId", e.SourceEventId),
                new SqlArg("$occurred", e.OccurredAtMicros),
                new SqlArg("$model", e.Model),
                new SqlArg("$project", e.ProjectId),
                new SqlArg("$workspace", e.WorkspaceId),
                new SqlArg("$owned", e.OwnedId),
                new SqlArg("$turn", e.TurnId),
                new SqlArg("$workflow", e.WorkflowId),
                new SqlArg("$inTok", e.InputTokens),
                new SqlArg("$outTok", e.OutputTokens),
                new SqlArg("$crTok", e.CacheReadTokens),
                new SqlArg("$cwTok", e.CacheWriteTokens),
                new SqlArg("$rTok", e.ReasoningTokens));
        }

        scope.Execute(
            """
            INSERT INTO usage_history_cursors(
                provider, provider_instance_id, source_kind, source_key, file_identity, byte_offset, updated_at_micros, last_model)
            VALUES ($provider, $instance, $kind, $sourceKey, $identity, $offset, $updated, $lastModel)
            ON CONFLICT(provider, provider_instance_id, source_kind, source_key) DO UPDATE SET
                file_identity = excluded.file_identity,
                byte_offset = excluded.byte_offset,
                updated_at_micros = excluded.updated_at_micros,
                last_model = excluded.last_model;
            """,
            new SqlArg("$provider", cursor.Provider),
            new SqlArg("$instance", cursor.InstanceId),
            new SqlArg("$kind", cursor.SourceKind),
            new SqlArg("$sourceKey", cursor.SourceKey),
            new SqlArg("$identity", cursor.FileIdentity),
            new SqlArg("$offset", cursor.ByteOffset),
            new SqlArg("$updated", cursor.UpdatedAtMicros),
            new SqlArg("$lastModel", cursor.LastModel));
    }

    internal static string CursorKey(string provider, string instanceId, string sourceKind, string sourceKey) =>
        $"{provider}\x1f{instanceId}\x1f{sourceKind}\x1f{sourceKey}";

    private (string CteSql, SqlArg[] Args) BuildFilteredCte(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var hasEngineUsage = TableExists("engine_usage", ct) && TableExists("engine_session", ct);

        // EngineFeed.Complete stores input_tokens = uncached + cached_read + cached_write.
        // Subtract cached_tokens for uncached input so input + output + cached never double-counts cached tokens.
        var engineSelect = """
            SELECT
                'engine:' || u.id AS event_key,
                COALESCE(NULLIF(TRIM(s.provider), ''), 'engine') AS provider,
                COALESCE(NULLIF(TRIM(s.model), ''), 'unknown') AS model,
                s.project_id AS project_id,
                COALESCE(NULLIF(TRIM(s.provider_session_id), ''), u.session_id) AS owned_id,
                u.provider_turn_id AS turn_id,
                u.run_id AS workflow_id,
                COALESCE(u.created_ms, u.updated_ms) * 1000 AS occurred_at_micros,
                MAX(COALESCE(u.input_tokens, 0) - COALESCE(u.cached_tokens, 0), 0) AS input_tokens,
                COALESCE(u.output_tokens, 0) AS output_tokens,
                COALESCE(u.cached_tokens, 0) AS cache_read_tokens,
                0 AS cache_write_tokens,
                0 AS reasoning_tokens,
                CASE
                    WHEN u.cost_nanodollars IS NULL THEN NULL
                    ELSE CAST(ROUND(u.cost_nanodollars / 1000.0) AS INTEGER)
                END AS reported_cost_micros
            FROM engine_usage u
            LEFT JOIN engine_session s ON s.id = u.session_id
            """;

        var historyDedupWhere = hasEngineUsage
            ? """
              WHERE NOT EXISTS (
                  SELECT 1
                  FROM engine_session es
                  JOIN engine_usage eu ON eu.session_id = es.id
                  WHERE es.provider_session_id = h.owned_id
                    AND (
                        (
                            NULLIF(TRIM(eu.provider_turn_id), '') IS NOT NULL
                            AND (eu.provider_turn_id = h.turn_id OR eu.provider_turn_id = h.source_event_id)
                        )
                        OR (
                            eu.created_ms < eu.updated_ms
                            AND h.occurred_at_micros BETWEEN eu.created_ms * 1000 AND eu.updated_ms * 1000
                        )
                        OR (
                            ABS(h.occurred_at_micros - COALESCE(eu.created_ms, eu.updated_ms) * 1000) <= 120000000
                            AND (h.input_tokens + h.cache_read_tokens + h.cache_write_tokens) = COALESCE(eu.input_tokens, 0)
                            AND h.output_tokens = COALESCE(eu.output_tokens, 0)
                            AND (h.cache_read_tokens + h.cache_write_tokens) = COALESCE(eu.cached_tokens, 0)
                        )
                    )
              )
              """
            : "";

        var historySelect = $"""
            SELECT
                'hist:' || CAST(h.id AS TEXT) AS event_key,
                h.provider AS provider,
                h.model AS model,
                h.project_id AS project_id,
                h.owned_id AS owned_id,
                h.turn_id AS turn_id,
                h.workflow_id AS workflow_id,
                h.occurred_at_micros AS occurred_at_micros,
                h.input_tokens AS input_tokens,
                h.output_tokens AS output_tokens,
                h.cache_read_tokens AS cache_read_tokens,
                h.cache_write_tokens AS cache_write_tokens,
                h.reasoning_tokens AS reasoning_tokens,
                h.reported_cost_micros AS reported_cost_micros
            FROM usage_history_events h
            {historyDedupWhere}
            """;

        var rawUnion = hasEngineUsage ? $"{engineSelect}\nUNION ALL\n{historySelect}" : historySelect;

        var predicates = new List<string>();
        var args = new List<SqlArg>();
        if (!string.IsNullOrWhiteSpace(query.Provider))
        {
            predicates.Add("e.provider = $provider");
            args.Add(new SqlArg("$provider", query.Provider.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(query.Model))
        {
            predicates.Add("e.model = $model");
            args.Add(new SqlArg("$model", query.Model.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(query.ProjectId))
        {
            predicates.Add("e.project_id = $projectId");
            args.Add(new SqlArg("$projectId", query.ProjectId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(query.WorkflowId))
        {
            predicates.Add("e.workflow_id = $workflowId");
            args.Add(new SqlArg("$workflowId", query.WorkflowId.Trim()));
        }
        if (query.StartMicros is { } startMicros)
        {
            predicates.Add("e.occurred_at_micros >= $startMicros");
            args.Add(new SqlArg("$startMicros", startMicros));
        }
        if (query.EndMicros is { } endMicros)
        {
            predicates.Add("e.occurred_at_micros < $endMicros");
            args.Add(new SqlArg("$endMicros", endMicros));
        }

        var whereSql = predicates.Count > 0 ? $"WHERE {string.Join(" AND ", predicates)}" : "";
        var cte = $$"""
            WITH raw_events AS (
                {{rawUnion}}
            ),
            filtered AS (
                SELECT
                    e.event_key,
                    e.provider,
                    e.model,
                    e.project_id,
                    e.owned_id,
                    e.turn_id,
                    e.workflow_id,
                    e.occurred_at_micros,
                    date(e.occurred_at_micros / 1000000, 'unixepoch', 'localtime') AS day,
                    e.input_tokens,
                    e.output_tokens,
                    e.cache_read_tokens,
                    e.cache_write_tokens,
                    e.reasoning_tokens,
                    (e.input_tokens + e.output_tokens + e.cache_read_tokens + e.cache_write_tokens) AS total_tokens,
                    e.reported_cost_micros,
                    {{NormalizedRateModelSql}} AS rate_model
                FROM raw_events e
                {{whereSql}}
            ),
            priced AS (
                SELECT
                    f.event_key,
                    f.provider,
                    f.model,
                    f.project_id,
                    f.owned_id,
                    f.turn_id,
                    f.workflow_id,
                    f.occurred_at_micros,
                    f.day,
                    f.input_tokens,
                    f.output_tokens,
                    f.cache_read_tokens,
                    f.cache_write_tokens,
                    f.reasoning_tokens,
                    f.total_tokens,
                    CASE
                        WHEN f.reported_cost_micros IS NOT NULL OR r.model IS NOT NULL THEN 1
                        ELSE 0
                    END AS is_priced,
                    COALESCE(
                        f.reported_cost_micros,
                        CASE
                            WHEN r.model IS NOT NULL THEN CAST(ROUND(
                                f.input_tokens * r.input_rate
                                + f.output_tokens * r.output_rate
                                + f.cache_read_tokens * r.cache_read_rate
                                + f.cache_write_tokens * r.cache_write_rate) AS INTEGER)
                        END
                    ) AS effective_cost_micros
                FROM filtered f
                LEFT JOIN usage_rates r ON r.model = f.rate_model
            )
            """;

        return (cte, [.. args]);
    }

    private bool TableExists(string name, CancellationToken ct) =>
        _db.QueryFirst(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name",
            row => row.Long(0),
            ct,
            new SqlArg("$name", name)) > 0;

    private static int ClampLimit(int? limit, int defaultLimit) =>
        Math.Clamp(limit ?? defaultLimit, 1, MaxRows);

    private static int ClampOffset(int? offset) =>
        Math.Clamp(offset ?? 0, 0, MaxOffset);

    private static SqlArg[] AppendPaging(SqlArg[] baseArgs, int limit, int offset) =>
        [.. baseArgs, new SqlArg("$limit", limit), new SqlArg("$offset", offset)];
}

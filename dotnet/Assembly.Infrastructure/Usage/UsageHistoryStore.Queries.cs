using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Usage;

internal sealed partial class UsageHistoryStore
{
    internal UsageSummaryDto ReadSummary(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var (cte, args) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}},
            agg AS (
                SELECT
                    COUNT(*) AS event_count,
                    COUNT(DISTINCT provider) AS provider_count,
                    COUNT(DISTINCT day) AS active_days,
                    COUNT(DISTINCT owned_id) AS session_count,
                    COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                    COUNT(DISTINCT workflow_id) AS workflow_count,
                    COALESCE(SUM(input_tokens), 0) AS input_tokens,
                    COALESCE(SUM(output_tokens), 0) AS output_tokens,
                    COALESCE(SUM(cache_read_tokens), 0) AS cache_read_tokens,
                    COALESCE(SUM(cache_write_tokens), 0) AS cache_write_tokens,
                    COALESCE(SUM(reasoning_tokens), 0) AS reasoning_tokens,
                    COALESCE(SUM(total_tokens), 0) AS total_tokens,
                    COALESCE(SUM(CASE WHEN is_priced = 1 THEN effective_cost_micros ELSE 0 END), 0) AS priced_cost_micros,
                    COALESCE(SUM(CASE WHEN is_priced = 1 THEN 1 ELSE 0 END), 0) AS priced_rows
                FROM priced
            )
            SELECT
                event_count,
                provider_count,
                active_days,
                session_count,
                turn_count,
                workflow_count,
                input_tokens,
                output_tokens,
                cache_read_tokens,
                cache_write_tokens,
                reasoning_tokens,
                total_tokens,
                CASE
                    WHEN total_tokens = 0 THEN 0
                    ELSE MIN(100, CAST(ROUND(100.0 * (cache_read_tokens + cache_write_tokens) / total_tokens) AS INTEGER))
                END AS cache_share_percent,
                CASE
                    WHEN priced_rows = 0 THEN NULL
                    ELSE priced_cost_micros
                END AS estimated_cost_micros
            FROM agg
            """;

        return _db.QueryFirst(sql, row => new UsageSummaryDto(
            EventCount: row.Long(0),
            ProviderCount: row.Long(1),
            ActiveDays: row.Long(2),
            SessionCount: row.Long(3),
            TurnCount: row.Long(4),
            WorkflowCount: row.Long(5),
            InputTokens: row.Long(6),
            OutputTokens: row.Long(7),
            CacheReadTokens: row.Long(8),
            CacheWriteTokens: row.Long(9),
            ReasoningTokens: row.Long(10),
            TotalTokens: row.Long(11),
            CacheSharePercent: row.Long(12),
            EstimatedCostMicros: row.IsNull(13) ? null : row.Long(13)),
            ct,
            args) ?? new UsageSummaryDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
    }

    internal IReadOnlyList<UsageBreakdownRowDto> ReadBreakdown(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 20);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}}
            SELECT
                provider,
                model,
                project_id,
                COUNT(*) AS event_count,
                COUNT(DISTINCT owned_id) AS session_count,
                COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                COUNT(DISTINCT workflow_id) AS workflow_count,
                COALESCE(SUM(input_tokens), 0) AS input_tokens,
                COALESCE(SUM(output_tokens), 0) AS output_tokens,
                COUNT(*) OVER () AS total_count
            FROM priced
            GROUP BY provider, model, project_id
            ORDER BY provider ASC, model ASC, project_id ASC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageBreakdownRowDto(
            Provider: row.Text(0),
            Model: row.Text(1),
            ProjectId: row.IsNull(2) ? null : row.Text(2),
            EventCount: row.Long(3),
            SessionCount: row.Long(4),
            TurnCount: row.Long(5),
            WorkflowCount: row.Long(6),
            InputTokens: row.Long(7),
            OutputTokens: row.Long(8),
            TotalCount: row.Long(9)),
            ct,
            args);
    }

    internal IReadOnlyList<UsageProviderSummaryRowDto> ReadProviderSummary(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 20);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}},
            per_provider AS (
                SELECT
                    provider,
                    COUNT(DISTINCT model) AS model_count,
                    COUNT(*) AS event_count,
                    COUNT(DISTINCT owned_id) AS session_count,
                    COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                    COUNT(DISTINCT workflow_id) AS workflow_count,
                    COALESCE(SUM(input_tokens), 0) AS input_tokens,
                    COALESCE(SUM(output_tokens), 0) AS output_tokens,
                    COALESCE(SUM(cache_read_tokens), 0) AS cache_read_tokens,
                    COALESCE(SUM(cache_write_tokens), 0) AS cache_write_tokens,
                    COALESCE(SUM(reasoning_tokens), 0) AS reasoning_tokens,
                    COALESCE(SUM(total_tokens), 0) AS total_tokens,
                    COALESCE(SUM(CASE WHEN is_priced = 1 THEN effective_cost_micros ELSE 0 END), 0) AS priced_cost_micros,
                    COALESCE(SUM(CASE WHEN is_priced = 1 THEN total_tokens ELSE 0 END), 0) AS priced_tokens,
                    COALESCE(SUM(CASE WHEN is_priced = 0 THEN total_tokens ELSE 0 END), 0) AS unpriced_tokens,
                    COALESCE(SUM(CASE WHEN is_priced = 1 THEN 1 ELSE 0 END), 0) AS priced_rows,
                    COALESCE(SUM(CASE WHEN is_priced = 0 THEN 1 ELSE 0 END), 0) AS unpriced_rows
                FROM priced
                GROUP BY provider
            ),
            latest_per_provider AS (
                SELECT
                    provider,
                    model AS last_model,
                    owned_id AS last_session_id,
                    project_id AS last_project_id,
                    occurred_at_micros AS last_seen_at_micros,
                    ROW_NUMBER() OVER (PARTITION BY provider ORDER BY occurred_at_micros DESC, event_key DESC) AS rn
                FROM priced
            ),
            decorated AS (
                SELECT
                    p.provider,
                    p.model_count,
                    p.event_count,
                    p.session_count,
                    p.turn_count,
                    p.workflow_count,
                    p.input_tokens,
                    p.output_tokens,
                    p.cache_read_tokens,
                    p.cache_write_tokens,
                    p.reasoning_tokens,
                    CASE WHEN p.priced_rows = 0 THEN NULL ELSE p.priced_cost_micros END AS estimated_cost_micros,
                    CASE
                        WHEN p.unpriced_rows = 0 THEN 0
                        WHEN p.total_tokens = 0 THEN CAST(ROUND(100.0 * p.unpriced_rows / p.event_count) AS INTEGER)
                        ELSE MAX(1, CAST(ROUND(100.0 * p.unpriced_tokens / p.total_tokens) AS INTEGER))
                    END AS unpriced_percent,
                    p.total_tokens,
                    SUM(p.total_tokens) OVER () AS range_total_tokens,
                    SUM(p.priced_cost_micros) OVER () AS range_priced_cost_micros,
                    SUM(p.priced_rows) OVER () AS range_priced_rows,
                    SUM(p.unpriced_rows) OVER () AS range_unpriced_rows,
                    SUM(p.unpriced_tokens) OVER () AS range_unpriced_tokens,
                    SUM(p.event_count) OVER () AS range_event_count,
                    l.last_model,
                    l.last_session_id,
                    l.last_project_id,
                    l.last_seen_at_micros
                FROM per_provider p
                LEFT JOIN latest_per_provider l ON l.provider = p.provider AND l.rn = 1
            )
            SELECT
                provider,
                model_count,
                event_count,
                session_count,
                turn_count,
                workflow_count,
                input_tokens,
                output_tokens,
                cache_read_tokens,
                cache_write_tokens,
                reasoning_tokens,
                estimated_cost_micros,
                unpriced_percent,
                total_tokens,
                range_total_tokens,
                CASE WHEN range_priced_rows = 0 THEN NULL ELSE range_priced_cost_micros END AS range_estimated_cost_micros,
                CASE
                    WHEN range_unpriced_rows = 0 THEN 0
                    WHEN range_total_tokens = 0 THEN CAST(ROUND(100.0 * range_unpriced_rows / range_event_count) AS INTEGER)
                    ELSE MAX(1, CAST(ROUND(100.0 * range_unpriced_tokens / range_total_tokens) AS INTEGER))
                END AS range_unpriced_percent,
                CASE
                    WHEN range_total_tokens = 0 THEN 0
                    ELSE CAST(ROUND(100.0 * total_tokens / range_total_tokens) AS INTEGER)
                END AS range_share_percent,
                COALESCE(last_model, 'unknown'),
                last_session_id,
                last_project_id,
                last_seen_at_micros
            FROM decorated
            ORDER BY total_tokens DESC, provider ASC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageProviderSummaryRowDto(
            Provider: row.Text(0),
            ModelCount: row.Long(1),
            EventCount: row.Long(2),
            SessionCount: row.Long(3),
            TurnCount: row.Long(4),
            WorkflowCount: row.Long(5),
            InputTokens: row.Long(6),
            OutputTokens: row.Long(7),
            CacheReadTokens: row.Long(8),
            CacheWriteTokens: row.Long(9),
            ReasoningTokens: row.Long(10),
            EstimatedCostMicros: row.IsNull(11) ? null : row.Long(11),
            UnpricedPercent: row.Long(12),
            TotalTokens: row.Long(13),
            RangeTotalTokens: row.Long(14),
            RangeEstimatedCostMicros: row.IsNull(15) ? null : row.Long(15),
            RangeUnpricedPercent: row.Long(16),
            RangeSharePercent: row.Long(17),
            LastModel: row.Text(18),
            LastSessionId: row.IsNull(19) ? null : row.Text(19),
            LastProjectId: row.IsNull(20) ? null : row.Text(20),
            LastSeenAtMicros: row.IsNull(21) ? null : row.Long(21)),
            ct,
            args);
    }

    internal IReadOnlyList<UsageDailyRowDto> ReadDaily(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 31);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}}
            SELECT
                day,
                provider,
                model,
                project_id,
                COUNT(*) AS event_count,
                COUNT(DISTINCT owned_id) AS session_count,
                COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                COUNT(DISTINCT workflow_id) AS workflow_count,
                COALESCE(SUM(input_tokens), 0) AS input_tokens,
                COALESCE(SUM(output_tokens), 0) AS output_tokens,
                CASE
                    WHEN COALESCE(SUM(CASE WHEN is_priced = 1 THEN 1 ELSE 0 END), 0) = 0 THEN NULL
                    ELSE COALESCE(SUM(CASE WHEN is_priced = 1 THEN effective_cost_micros ELSE 0 END), 0)
                END AS estimated_cost_micros
            FROM priced
            GROUP BY day, provider, model, project_id
            ORDER BY day DESC, provider ASC, model ASC, project_id ASC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageDailyRowDto(
            Day: row.Text(0),
            Provider: row.Text(1),
            Model: row.Text(2),
            ProjectId: row.IsNull(3) ? null : row.Text(3),
            EventCount: row.Long(4),
            SessionCount: row.Long(5),
            TurnCount: row.Long(6),
            WorkflowCount: row.Long(7),
            InputTokens: row.Long(8),
            OutputTokens: row.Long(9),
            EstimatedCostMicros: row.IsNull(10) ? null : row.Long(10)),
            ct,
            args);
    }

    internal IReadOnlyList<UsageDailyTotalsRowDto> ReadDailyTotals(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 42);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}},
            daily AS (
                SELECT
                    day,
                    COUNT(*) AS event_count,
                    COUNT(DISTINCT owned_id) AS session_count,
                    COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                    COUNT(DISTINCT workflow_id) AS workflow_count,
                    COALESCE(SUM(input_tokens), 0) AS input_tokens,
                    COALESCE(SUM(output_tokens), 0) AS output_tokens,
                    COALESCE(SUM(cache_read_tokens), 0) AS cache_read_tokens,
                    COALESCE(SUM(cache_write_tokens), 0) AS cache_write_tokens,
                    COALESCE(SUM(reasoning_tokens), 0) AS reasoning_tokens,
                    CASE
                        WHEN COALESCE(SUM(CASE WHEN is_priced = 1 THEN 1 ELSE 0 END), 0) = 0 THEN NULL
                        ELSE COALESCE(SUM(CASE WHEN is_priced = 1 THEN effective_cost_micros ELSE 0 END), 0)
                    END AS estimated_cost_micros,
                    COALESCE(SUM(total_tokens), 0) AS total_tokens
                FROM priced
                GROUP BY day
            )
            SELECT
                day,
                event_count,
                session_count,
                turn_count,
                workflow_count,
                input_tokens,
                output_tokens,
                cache_read_tokens,
                cache_write_tokens,
                reasoning_tokens,
                estimated_cost_micros,
                total_tokens,
                MAX(total_tokens) OVER () AS range_max_tokens,
                FIRST_VALUE(day) OVER (ORDER BY total_tokens DESC, day DESC) AS best_day
            FROM daily
            ORDER BY day DESC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageDailyTotalsRowDto(
            Day: row.Text(0),
            EventCount: row.Long(1),
            SessionCount: row.Long(2),
            TurnCount: row.Long(3),
            WorkflowCount: row.Long(4),
            InputTokens: row.Long(5),
            OutputTokens: row.Long(6),
            CacheReadTokens: row.Long(7),
            CacheWriteTokens: row.Long(8),
            ReasoningTokens: row.Long(9),
            EstimatedCostMicros: row.IsNull(10) ? null : row.Long(10),
            TotalTokens: row.Long(11),
            RangeMaxTokens: row.Long(12),
            BestDay: row.Text(13)),
            ct,
            args);
    }

    internal UsageTokenBreakdownDto ReadTokenBreakdown(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var (cte, args) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}}
            SELECT
                COALESCE(SUM(input_tokens), 0),
                COALESCE(SUM(output_tokens), 0),
                COALESCE(SUM(cache_read_tokens), 0),
                COALESCE(SUM(cache_write_tokens), 0),
                COALESCE(SUM(reasoning_tokens), 0),
                COALESCE(SUM(total_tokens), 0)
            FROM priced
            """;

        return _db.QueryFirst(sql, row => new UsageTokenBreakdownDto(
            InputTokens: row.Long(0),
            OutputTokens: row.Long(1),
            CacheReadTokens: row.Long(2),
            CacheWriteTokens: row.Long(3),
            ReasoningTokens: row.Long(4),
            TotalTokens: row.Long(5)),
            ct,
            args) ?? new UsageTokenBreakdownDto(0, 0, 0, 0, 0, 0);
    }

    internal IReadOnlyList<UsageProviderDailyTotalsRowDto> ReadProviderDailyTotals(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 84);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}}
            SELECT
                day,
                provider,
                COUNT(*) AS event_count,
                COUNT(DISTINCT owned_id) AS session_count,
                COUNT(DISTINCT COALESCE(turn_id, event_key)) AS turn_count,
                COUNT(DISTINCT workflow_id) AS workflow_count,
                COALESCE(SUM(input_tokens), 0) AS input_tokens,
                COALESCE(SUM(output_tokens), 0) AS output_tokens,
                COALESCE(SUM(cache_read_tokens), 0) AS cache_read_tokens,
                COALESCE(SUM(cache_write_tokens), 0) AS cache_write_tokens,
                COALESCE(SUM(reasoning_tokens), 0) AS reasoning_tokens,
                CASE
                    WHEN COALESCE(SUM(CASE WHEN is_priced = 1 THEN 1 ELSE 0 END), 0) = 0 THEN NULL
                    ELSE COALESCE(SUM(CASE WHEN is_priced = 1 THEN effective_cost_micros ELSE 0 END), 0)
                END AS estimated_cost_micros,
                COALESCE(SUM(total_tokens), 0) AS total_tokens
            FROM priced
            GROUP BY day, provider
            ORDER BY day DESC, provider ASC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageProviderDailyTotalsRowDto(
            Day: row.Text(0),
            Provider: row.Text(1),
            EventCount: row.Long(2),
            SessionCount: row.Long(3),
            TurnCount: row.Long(4),
            WorkflowCount: row.Long(5),
            InputTokens: row.Long(6),
            OutputTokens: row.Long(7),
            CacheReadTokens: row.Long(8),
            CacheWriteTokens: row.Long(9),
            ReasoningTokens: row.Long(10),
            EstimatedCostMicros: row.IsNull(11) ? null : row.Long(11),
            TotalTokens: row.Long(12)),
            ct,
            args);
    }

    internal IReadOnlyList<UsageCostInputRowDto> ReadCostInputs(UsageHistoryQueryArgs query, CancellationToken ct)
    {
        var limit = ClampLimit(query.Limit, defaultLimit: 200);
        var offset = ClampOffset(query.Offset);
        var (cte, baseArgs) = BuildFilteredCte(query, ct);
        var sql = $$"""
            {{cte}}
            SELECT
                provider,
                model,
                COALESCE(SUM(input_tokens), 0) AS input_tokens,
                COALESCE(SUM(output_tokens), 0) AS output_tokens,
                COALESCE(SUM(cache_read_tokens), 0) AS cache_read_tokens,
                COALESCE(SUM(cache_write_tokens), 0) AS cache_write_tokens,
                COALESCE(SUM(reasoning_tokens), 0) AS reasoning_tokens
            FROM priced
            GROUP BY provider, model
            ORDER BY provider ASC, model ASC
            LIMIT $limit OFFSET $offset
            """;

        var args = AppendPaging(baseArgs, limit, offset);
        return _db.Query(sql, row => new UsageCostInputRowDto(
            Provider: row.Text(0),
            Model: row.Text(1),
            InputTokens: row.Long(2),
            OutputTokens: row.Long(3),
            CacheReadTokens: row.Long(4),
            CacheWriteTokens: row.Long(5),
            ReasoningTokens: row.Long(6)),
            ct,
            args);
    }
}

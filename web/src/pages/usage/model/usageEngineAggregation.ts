/**
 * usageEngineAggregation.ts — pure aggregation over live `.NET` Engine `usage`
 * stream records and `engine/usage` session totals.
 *
 * PURE: no DOM, no Svelte runes, no socket imports — directly testable in Node.
 */
import { usageHeatmapQuery, usageRangeQuery } from './usageAnalytics.ts';
import type {
  EngineSessionUsageSnapshot,
  EngineUsageStreamRecord,
  UsageDailyTotalsRow,
  UsageProviderDailyTotalsRow,
  UsageProviderSummaryRow,
  UsageRange,
  UsageSummary
} from './usageTypes.ts';

export interface EngineUsageAggregationView {
  summary: UsageSummary;
  providerSummary: UsageProviderSummaryRow[];
  providerRollups: Record<'today' | 'yesterday' | '30-days', UsageProviderSummaryRow[]>;
  dailyTotals: UsageDailyTotalsRow[];
  providerDailyTotals: UsageProviderDailyTotalsRow[];
}

export interface EngineUsageTotalsInput {
  inputTokens?: number | null;
  outputTokens?: number | null;
  cachedTokens?: number | null;
  costNanodollars?: number | null;
  toolDurationMs?: number | null;
  turnDurationMs?: number | null;
  toolCalls?: number;
  mcpCalls?: number;
}

function asNonNegativeInt(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? Math.trunc(value) : 0;
}

function asNullableNumber(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function asString(value: unknown): string | null {
  return typeof value === 'string' && value.trim() ? value.trim() : null;
}

function localDayString(epochMs: number): string {
  const date = new Date(epochMs);
  return [
    date.getFullYear(),
    String(date.getMonth() + 1).padStart(2, '0'),
    String(date.getDate()).padStart(2, '0')
  ].join('-');
}

export function nanodollarsToMicros(nanodollars: number | null | undefined): number | null {
  if (typeof nanodollars !== 'number' || !Number.isFinite(nanodollars)) return null;
  return Math.round(nanodollars / 1_000);
}

/**
 * Engine `inputTokens` already includes cached read and cached write tokens
 * (`EngineFeed.Complete`: `uncached + read + write`), so total Engine tokens
 * are `inputTokens + outputTokens` without adding `cachedTokens` again.
 */
export function engineTotalTokens(inputTokens: number, outputTokens: number): number {
  return inputTokens + outputTokens;
}

/**
 * Builds the `EngineSessionUsageSnapshot` returned by `refreshActiveSessionUsage`
 * without double-counting cached input tokens.
 */
export function buildEngineSessionUsageSnapshot(
  args: { sessionId: string; label: string; machine?: string | null },
  totals: EngineUsageTotalsInput,
  fetchedAtMs: number = Date.now()
): EngineSessionUsageSnapshot {
  const inputTokens = asNonNegativeInt(totals.inputTokens);
  const outputTokens = asNonNegativeInt(totals.outputTokens);
  const cachedTokens = asNonNegativeInt(totals.cachedTokens);
  return {
    entityKind: 'session',
    entityId: args.sessionId,
    label: args.label,
    machine: args.machine ?? null,
    inputTokens,
    outputTokens,
    cachedTokens,
    totalTokens: engineTotalTokens(inputTokens, outputTokens),
    costMicros: nanodollarsToMicros(totals.costNanodollars),
    toolDurationMs: asNonNegativeInt(totals.toolDurationMs),
    turnDurationMs: asNonNegativeInt(totals.turnDurationMs),
    toolCalls: asNonNegativeInt(totals.toolCalls),
    mcpCalls: asNonNegativeInt(totals.mcpCalls),
    fetchedAtMs
  };
}

/** Converts a raw Engine `usage` stream item into a typed usage record. */
export function parseEngineUsageRecord(
  id: string,
  value: Record<string, unknown>,
  sessionLookup: (sessionId: string) => { provider?: string | null; projectId?: string | null } | null
): EngineUsageStreamRecord | null {
  const sessionId = asString(value.sessionId);
  if (!sessionId) return null;
  const session = sessionLookup(sessionId);
  const createdMs = asNonNegativeInt(value.createdMs) || asNonNegativeInt(value.updatedMs);
  return {
    id,
    sessionId,
    runId: asString(value.runId),
    createdMs,
    inputTokens: asNonNegativeInt(value.inputTokens),
    outputTokens: asNonNegativeInt(value.outputTokens),
    cachedTokens: asNonNegativeInt(value.cachedTokens),
    costNanodollars: asNullableNumber(value.costNanodollars),
    durationMs: asNonNegativeInt(value.durationMs),
    provider: session?.provider?.trim() || 'engine',
    projectId: session?.projectId ?? null
  };
}

function filterByWindow(
  records: readonly EngineUsageStreamRecord[],
  startMicros?: number | null,
  endMicros?: number | null
): EngineUsageStreamRecord[] {
  const startMs = startMicros == null ? null : startMicros / 1_000;
  const endMs = endMicros == null ? null : endMicros / 1_000;
  return records.filter((record) => {
    if (startMs !== null && record.createdMs < startMs) return false;
    if (endMs !== null && record.createdMs >= endMs) return false;
    return true;
  });
}

function recordTotalTokens(record: EngineUsageStreamRecord): number {
  return engineTotalTokens(record.inputTokens, record.outputTokens);
}

function recordUncachedInputTokens(record: EngineUsageStreamRecord): number {
  return Math.max(0, record.inputTokens - record.cachedTokens);
}

function unpricedPercentFor(
  unpricedTokens: number,
  totalTokens: number,
  unpricedRecordCount: number,
  totalRecordCount: number
): number {
  if (totalTokens > 0) return Math.round((unpricedTokens / totalTokens) * 100);
  if (totalRecordCount > 0) return Math.round((unpricedRecordCount / totalRecordCount) * 100);
  return 0;
}

function summarizeProviders(
  records: readonly EngineUsageStreamRecord[]
): UsageProviderSummaryRow[] {
  const byProvider = new Map<string, EngineUsageStreamRecord[]>();
  let rangeTotalTokens = 0;
  let rangeUnpricedTokens = 0;
  let rangeUnpricedRecords = 0;
  let rangeCostNano = 0;
  let rangeHasCost = false;

  for (const record of records) {
    const list = byProvider.get(record.provider) ?? [];
    list.push(record);
    byProvider.set(record.provider, list);
    const tokens = recordTotalTokens(record);
    rangeTotalTokens += tokens;
    if (record.costNanodollars !== null) {
      rangeCostNano += record.costNanodollars;
      rangeHasCost = true;
    } else {
      rangeUnpricedTokens += tokens;
      rangeUnpricedRecords += 1;
    }
  }

  const rangeEstimatedCostMicros = rangeHasCost ? nanodollarsToMicros(rangeCostNano) : null;
  const rangeUnpricedPercent = unpricedPercentFor(
    rangeUnpricedTokens,
    rangeTotalTokens,
    rangeUnpricedRecords,
    records.length
  );

  return [...byProvider.entries()]
    .map(([provider, group]) => {
      const sessions = new Set<string>();
      const runs = new Set<string>();
      let uncachedInputTokens = 0;
      let rawInputTokens = 0;
      let outputTokens = 0;
      let cachedTokens = 0;
      let unpricedTokens = 0;
      let unpricedRecords = 0;
      let costNano = 0;
      let hasCost = false;
      let latest: EngineUsageStreamRecord | null = null;

      for (const item of group) {
        sessions.add(item.sessionId);
        if (item.runId) runs.add(item.runId);
        uncachedInputTokens += recordUncachedInputTokens(item);
        rawInputTokens += item.inputTokens;
        outputTokens += item.outputTokens;
        cachedTokens += item.cachedTokens;
        const itemTokens = recordTotalTokens(item);
        if (item.costNanodollars !== null) {
          costNano += item.costNanodollars;
          hasCost = true;
        } else {
          unpricedTokens += itemTokens;
          unpricedRecords += 1;
        }
        if (!latest || item.createdMs >= latest.createdMs) latest = item;
      }

      const totalTokens = engineTotalTokens(rawInputTokens, outputTokens);
      const rangeSharePercent =
        rangeTotalTokens > 0 ? Math.round((totalTokens / rangeTotalTokens) * 100) : 0;

      return {
        provider,
        modelCount: 1,
        eventCount: group.length,
        sessionCount: sessions.size,
        turnCount: group.length,
        workflowCount: runs.size,
        inputTokens: uncachedInputTokens,
        outputTokens,
        cacheReadTokens: cachedTokens,
        cacheWriteTokens: 0,
        reasoningTokens: 0,
        estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null,
        unpricedPercent: unpricedPercentFor(
          unpricedTokens,
          totalTokens,
          unpricedRecords,
          group.length
        ),
        totalTokens,
        rangeTotalTokens,
        rangeEstimatedCostMicros,
        rangeUnpricedPercent,
        rangeSharePercent,
        lastModel: provider,
        lastSessionId: latest?.sessionId ?? null,
        lastProjectId: latest?.projectId ?? null,
        lastSeenAtMicros: latest ? latest.createdMs * 1_000 : null
      } satisfies UsageProviderSummaryRow;
    })
    .sort((a, b) => b.totalTokens - a.totalTokens || a.provider.localeCompare(b.provider));
}

function summarizeDailyTotals(
  records: readonly EngineUsageStreamRecord[]
): UsageDailyTotalsRow[] {
  const byDay = new Map<string, EngineUsageStreamRecord[]>();
  for (const record of records) {
    if (!record.createdMs) continue;
    const day = localDayString(record.createdMs);
    const list = byDay.get(day) ?? [];
    list.push(record);
    byDay.set(day, list);
  }

  let rangeMaxTokens = 0;
  let bestDay = '';
  const preliminary = [...byDay.entries()]
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([day, group]) => {
      const sessions = new Set<string>();
      const runs = new Set<string>();
      let uncachedInputTokens = 0;
      let rawInputTokens = 0;
      let outputTokens = 0;
      let cachedTokens = 0;
      let costNano = 0;
      let hasCost = false;
      for (const item of group) {
        sessions.add(item.sessionId);
        if (item.runId) runs.add(item.runId);
        uncachedInputTokens += recordUncachedInputTokens(item);
        rawInputTokens += item.inputTokens;
        outputTokens += item.outputTokens;
        cachedTokens += item.cachedTokens;
        if (item.costNanodollars !== null) {
          costNano += item.costNanodollars;
          hasCost = true;
        }
      }
      const totalTokens = engineTotalTokens(rawInputTokens, outputTokens);
      if (totalTokens > rangeMaxTokens) {
        rangeMaxTokens = totalTokens;
        bestDay = day;
      }
      return {
        day,
        eventCount: group.length,
        sessionCount: sessions.size,
        turnCount: group.length,
        workflowCount: runs.size,
        inputTokens: uncachedInputTokens,
        outputTokens,
        cacheReadTokens: cachedTokens,
        cacheWriteTokens: 0,
        reasoningTokens: 0,
        estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null,
        totalTokens
      };
    });

  return preliminary.map((row) => ({ ...row, rangeMaxTokens, bestDay }));
}

function summarizeProviderDailyTotals(
  records: readonly EngineUsageStreamRecord[]
): UsageProviderDailyTotalsRow[] {
  const byKey = new Map<string, { day: string; provider: string; rows: EngineUsageStreamRecord[] }>();
  for (const record of records) {
    if (!record.createdMs) continue;
    const day = localDayString(record.createdMs);
    const key = `${day}::${record.provider}`;
    const entry = byKey.get(key) ?? { day, provider: record.provider, rows: [] };
    entry.rows.push(record);
    byKey.set(key, entry);
  }
  return [...byKey.values()].map(({ day, provider, rows }) => {
    const sessions = new Set<string>();
    const runs = new Set<string>();
    let uncachedInputTokens = 0;
    let rawInputTokens = 0;
    let outputTokens = 0;
    let cachedTokens = 0;
    let costNano = 0;
    let hasCost = false;
    for (const item of rows) {
      sessions.add(item.sessionId);
      if (item.runId) runs.add(item.runId);
      uncachedInputTokens += recordUncachedInputTokens(item);
      rawInputTokens += item.inputTokens;
      outputTokens += item.outputTokens;
      cachedTokens += item.cachedTokens;
      if (item.costNanodollars !== null) {
        costNano += item.costNanodollars;
        hasCost = true;
      }
    }
    return {
      day,
      provider,
      eventCount: rows.length,
      sessionCount: sessions.size,
      turnCount: rows.length,
      workflowCount: runs.size,
      inputTokens: uncachedInputTokens,
      outputTokens,
      cacheReadTokens: cachedTokens,
      cacheWriteTokens: 0,
      reasoningTokens: 0,
      estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null,
      totalTokens: engineTotalTokens(rawInputTokens, outputTokens)
    };
  });
}

export function aggregateEngineUsageRecords(
  records: readonly EngineUsageStreamRecord[],
  range: UsageRange,
  now: Date = new Date()
): EngineUsageAggregationView {
  const query = usageRangeQuery(range, now);
  const inRange = filterByWindow(records, query.startMicros, query.endMicros);
  const heatmapWin = usageHeatmapQuery(range, now);
  const inHeatmap = filterByWindow(records, heatmapWin.startMicros, heatmapWin.endMicros);
  const thirtyWin = usageRangeQuery('30-days', now);
  const inThirty = filterByWindow(records, thirtyWin.startMicros, thirtyWin.endMicros);

  const sessions = new Set<string>();
  const runs = new Set<string>();
  const providers = new Set<string>();
  const activeDays = new Set<string>();
  let uncachedInputTokens = 0;
  let rawInputTokens = 0;
  let outputTokens = 0;
  let cachedTokens = 0;
  let costNano = 0;
  let hasCost = false;

  for (const item of inRange) {
    sessions.add(item.sessionId);
    if (item.runId) runs.add(item.runId);
    providers.add(item.provider);
    if (item.createdMs) activeDays.add(localDayString(item.createdMs));
    uncachedInputTokens += recordUncachedInputTokens(item);
    rawInputTokens += item.inputTokens;
    outputTokens += item.outputTokens;
    cachedTokens += item.cachedTokens;
    if (item.costNanodollars !== null) {
      costNano += item.costNanodollars;
      hasCost = true;
    }
  }

  const totalTokens = engineTotalTokens(rawInputTokens, outputTokens);
  const summary: UsageSummary = {
    eventCount: inRange.length,
    providerCount: providers.size,
    activeDays: activeDays.size,
    sessionCount: sessions.size,
    turnCount: inRange.length,
    workflowCount: runs.size,
    inputTokens: uncachedInputTokens,
    outputTokens,
    cacheReadTokens: cachedTokens,
    cacheWriteTokens: 0,
    reasoningTokens: 0,
    totalTokens,
    cacheSharePercent:
      totalTokens > 0 ? Math.min(100, Math.round((cachedTokens / totalTokens) * 100)) : 0,
    estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null
  };

  const todayWin = usageRangeQuery('today', now);
  const yesterdayWin = usageRangeQuery('yesterday', now);

  return {
    summary,
    providerSummary: summarizeProviders(inRange),
    providerRollups: {
      today: summarizeProviders(filterByWindow(records, todayWin.startMicros, todayWin.endMicros)),
      yesterday: summarizeProviders(
        filterByWindow(records, yesterdayWin.startMicros, yesterdayWin.endMicros)
      ),
      '30-days': summarizeProviders(inThirty)
    },
    dailyTotals: summarizeDailyTotals(inHeatmap),
    providerDailyTotals: summarizeProviderDailyTotals(inThirty)
  };
}

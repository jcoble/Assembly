/**
 * usageEngineAggregation.ts — pure aggregation over live `.NET` Engine `usage`
 * stream records and `engine/usage` session totals.
 *
 * PURE: no DOM, no Svelte runes, no socket imports — directly testable in Node.
 */
import { usageHeatmapQuery, usageRangeQuery } from './usageAnalytics.ts';
import type {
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
  return record.inputTokens + record.outputTokens + record.cachedTokens;
}

function summarizeProviders(
  records: readonly EngineUsageStreamRecord[]
): UsageProviderSummaryRow[] {
  const byProvider = new Map<string, EngineUsageStreamRecord[]>();
  let rangeTotalTokens = 0;
  let rangeCostNano = 0;
  let rangeHasCost = false;

  for (const record of records) {
    const list = byProvider.get(record.provider) ?? [];
    list.push(record);
    byProvider.set(record.provider, list);
    rangeTotalTokens += recordTotalTokens(record);
    if (record.costNanodollars !== null) {
      rangeCostNano += record.costNanodollars;
      rangeHasCost = true;
    }
  }

  const rangeEstimatedCostMicros = rangeHasCost ? nanodollarsToMicros(rangeCostNano) : null;

  return [...byProvider.entries()]
    .map(([provider, group]) => {
      const sessions = new Set<string>();
      const runs = new Set<string>();
      let inputTokens = 0;
      let outputTokens = 0;
      let cachedTokens = 0;
      let costNano = 0;
      let hasCost = false;
      let latest: EngineUsageStreamRecord | null = null;

      for (const item of group) {
        sessions.add(item.sessionId);
        if (item.runId) runs.add(item.runId);
        inputTokens += item.inputTokens;
        outputTokens += item.outputTokens;
        cachedTokens += item.cachedTokens;
        if (item.costNanodollars !== null) {
          costNano += item.costNanodollars;
          hasCost = true;
        }
        if (!latest || item.createdMs >= latest.createdMs) latest = item;
      }

      const totalTokens = inputTokens + outputTokens + cachedTokens;
      const rangeSharePercent =
        rangeTotalTokens > 0 ? Math.round((totalTokens / rangeTotalTokens) * 100) : 0;

      return {
        provider,
        modelCount: 1,
        eventCount: group.length,
        sessionCount: sessions.size,
        turnCount: group.length,
        workflowCount: runs.size,
        inputTokens,
        outputTokens,
        cacheReadTokens: cachedTokens,
        cacheWriteTokens: 0,
        reasoningTokens: 0,
        estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null,
        unpricedPercent: hasCost ? 0 : 100,
        totalTokens,
        rangeTotalTokens,
        rangeEstimatedCostMicros,
        rangeUnpricedPercent: rangeHasCost ? 0 : 100,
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
      let inputTokens = 0;
      let outputTokens = 0;
      let cachedTokens = 0;
      let costNano = 0;
      let hasCost = false;
      for (const item of group) {
        sessions.add(item.sessionId);
        if (item.runId) runs.add(item.runId);
        inputTokens += item.inputTokens;
        outputTokens += item.outputTokens;
        cachedTokens += item.cachedTokens;
        if (item.costNanodollars !== null) {
          costNano += item.costNanodollars;
          hasCost = true;
        }
      }
      const totalTokens = inputTokens + outputTokens + cachedTokens;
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
        inputTokens,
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
    let inputTokens = 0;
    let outputTokens = 0;
    let cachedTokens = 0;
    let costNano = 0;
    let hasCost = false;
    for (const item of rows) {
      sessions.add(item.sessionId);
      if (item.runId) runs.add(item.runId);
      inputTokens += item.inputTokens;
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
      inputTokens,
      outputTokens,
      cacheReadTokens: cachedTokens,
      cacheWriteTokens: 0,
      reasoningTokens: 0,
      estimatedCostMicros: hasCost ? nanodollarsToMicros(costNano) : null,
      totalTokens: inputTokens + outputTokens + cachedTokens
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
  let inputTokens = 0;
  let outputTokens = 0;
  let cachedTokens = 0;
  let costNano = 0;
  let hasCost = false;

  for (const item of inRange) {
    sessions.add(item.sessionId);
    if (item.runId) runs.add(item.runId);
    providers.add(item.provider);
    if (item.createdMs) activeDays.add(localDayString(item.createdMs));
    inputTokens += item.inputTokens;
    outputTokens += item.outputTokens;
    cachedTokens += item.cachedTokens;
    if (item.costNanodollars !== null) {
      costNano += item.costNanodollars;
      hasCost = true;
    }
  }

  const totalTokens = inputTokens + outputTokens + cachedTokens;
  const summary: UsageSummary = {
    eventCount: inRange.length,
    providerCount: providers.size,
    activeDays: activeDays.size,
    sessionCount: sessions.size,
    turnCount: inRange.length,
    workflowCount: runs.size,
    inputTokens,
    outputTokens,
    cacheReadTokens: cachedTokens,
    cacheWriteTokens: 0,
    reasoningTokens: 0,
    totalTokens,
    cacheSharePercent: totalTokens > 0 ? Math.round((cachedTokens / totalTokens) * 100) : 0,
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

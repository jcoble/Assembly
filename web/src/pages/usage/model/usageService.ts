import {
  readCurrentProviderUsage,
  readEngineEntityUsage,
  readUsageBreakdown,
  readUsageCostInputs,
  readUsageDaily,
  readUsageDailyTotals,
  readUsageProviderDailyTotals,
  readUsageProviderSummary,
  readUsageSummary,
  readUsageTokenBreakdown,
  refreshUsageHistory
} from '../api/usageSocket.ts';
import type {
  ProviderUsageSnapshot,
  UsageBreakdownRow,
  UsageCostInputRow,
  UsageDailyRow,
  UsageDailyTotalsRow,
  UsageHistoryQuery,
  UsageProviderDailyTotalsRow,
  UsageProviderSummaryRow,
  UsageSummary,
  UsageTokenBreakdown
} from './usageTypes.ts';

const currentInFlight = new Map<string, Promise<ProviderUsageSnapshot | null>>();

export const usageService = {
  readEngineEntityUsage,
  async readCurrent(
    provider: string | null,
    instanceId: string | null,
    signal?: AbortSignal
  ): Promise<ProviderUsageSnapshot | null> {
    const key = `${provider ?? 'unknown'}:${instanceId ?? 'unknown'}`;
    const existing = currentInFlight.get(key);
    if (existing) return await existing;
    const request = readCurrentProviderUsageOnce(key, provider, instanceId, signal);
    currentInFlight.set(key, request);
    return await request;
  },
  async readSummary(query?: UsageHistoryQuery, signal?: AbortSignal): Promise<UsageSummary | null> {
    return await readUsageSummary(query, signal);
  },
  async readBreakdown(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageBreakdownRow[] | null> {
    return await readUsageBreakdown(query, signal);
  },
  async readProviderSummary(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageProviderSummaryRow[] | null> {
    return await readUsageProviderSummary(query, signal);
  },
  async readDaily(query?: UsageHistoryQuery, signal?: AbortSignal): Promise<UsageDailyRow[] | null> {
    return await readUsageDaily(query, signal);
  },
  async readDailyTotals(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageDailyTotalsRow[] | null> {
    return await readUsageDailyTotals(query, signal);
  },
  async readTokenBreakdown(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageTokenBreakdown | null> {
    return await readUsageTokenBreakdown(query, signal);
  },
  async readProviderDailyTotals(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageProviderDailyTotalsRow[] | null> {
    return await readUsageProviderDailyTotals(query, signal);
  },
  async readCostInputs(
    query?: UsageHistoryQuery,
    signal?: AbortSignal
  ): Promise<UsageCostInputRow[] | null> {
    return await readUsageCostInputs(query, signal);
  },
  async refreshHistory(signal?: AbortSignal): Promise<number | null> {
    return await refreshUsageHistory(signal);
  }
};

async function readCurrentProviderUsageOnce(
  key: string,
  provider: string | null,
  instanceId: string | null,
  signal?: AbortSignal
): Promise<ProviderUsageSnapshot | null> {
  try {
    return await readCurrentProviderUsage(provider, instanceId, signal);
  } finally {
    currentInFlight.delete(key);
  }
}

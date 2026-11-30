/**
 * usageSocket.ts — combines live `.NET` `engine/usage` RPC & Engine `usage`
 * stream subscriptions with typed `backendGap()` functions for unported
 * provider quota windows and historical SQLite transcript analytics.
 */
import {
  backendGap,
  engineStreamStore,
  fetchEngineUsage,
  type EngineUsageTotalsDto
} from '@/shared/api';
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
} from '../model/usageTypes.ts';

/** Live `.NET` `engine/usage` RPC for a session, workflow run, or step. */
export async function readEngineEntityUsage(
  args: { entityKind: 'session' | 'run' | 'step'; entityId: string; machine?: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<EngineUsageTotalsDto> {
  return await fetchEngineUsage(args, options);
}

/** Live `.NET` Engine `usage` stream subscription (`usage` + `tool_call` items). */
export function watchEngineUsageStream(machine: string): () => void {
  return engineStreamStore.watchScope({ machine, topic: 'usage', key: null });
}

export async function readCurrentProviderUsage(
  _provider: string | null,
  _instanceId: string | null,
  _signal?: AbortSignal
): Promise<ProviderUsageSnapshot | null> {
  return backendGap('usage', 'readCurrentProviderUsage', 'shell/usage/usageBackend.ts');
}

export async function readUsageSummary(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageSummary | null> {
  return backendGap('usage', 'readSummary', 'shell/usage/usageBackend.ts');
}

export async function readUsageBreakdown(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageBreakdownRow[] | null> {
  return backendGap('usage', 'readBreakdown', 'shell/usage/usageBackend.ts');
}

export async function readUsageProviderSummary(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageProviderSummaryRow[] | null> {
  return backendGap('usage', 'readProviderSummary', 'shell/usage/usageBackend.ts');
}

export async function readUsageDaily(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageDailyRow[] | null> {
  return backendGap('usage', 'readDaily', 'shell/usage/usageBackend.ts');
}

export async function readUsageDailyTotals(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageDailyTotalsRow[] | null> {
  return backendGap('usage', 'readDailyTotals', 'shell/usage/usageBackend.ts');
}

export async function readUsageTokenBreakdown(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageTokenBreakdown | null> {
  return backendGap('usage', 'readTokenBreakdown', 'shell/usage/usageBackend.ts');
}

export async function readUsageProviderDailyTotals(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageProviderDailyTotalsRow[] | null> {
  return backendGap('usage', 'readProviderDailyTotals', 'shell/usage/usageBackend.ts');
}

export async function readUsageCostInputs(
  _query: UsageHistoryQuery = {},
  _signal?: AbortSignal
): Promise<UsageCostInputRow[] | null> {
  return backendGap('usage', 'readCostInputs', 'shell/usage/usageBackend.ts');
}

export async function refreshUsageHistory(_signal?: AbortSignal): Promise<number | null> {
  return backendGap('usage', 'refreshHistory', 'shell/usage/usageBackend.ts');
}

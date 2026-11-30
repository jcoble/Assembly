/**
 * usageSocket.ts — live `.NET` RPCs for `engine/usage`, Engine `usage` stream subscriptions,
 * live provider quota windows (`usage/readCurrentProviderUsage`), and SQLite historical analytics (`usage/*`).
 */
import {
  engineStreamStore,
  fetchEngineUsage,
  socketClient,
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

function toQueryArgs(query: UsageHistoryQuery): Record<string, unknown> {
  return {
    ...(query.provider !== undefined ? { provider: query.provider } : {}),
    ...(query.model !== undefined ? { model: query.model } : {}),
    ...(query.projectId !== undefined ? { projectId: query.projectId } : {}),
    ...(query.workflowId !== undefined ? { workflowId: query.workflowId } : {}),
    ...(query.startMicros !== undefined ? { startMicros: query.startMicros } : {}),
    ...(query.endMicros !== undefined ? { endMicros: query.endMicros } : {}),
    ...(query.limit !== undefined ? { limit: query.limit } : {}),
    ...(query.offset !== undefined ? { offset: query.offset } : {})
  };
}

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
  provider: string | null,
  instanceId: string | null,
  signal?: AbortSignal
): Promise<ProviderUsageSnapshot | null> {
  return await socketClient.call<ProviderUsageSnapshot>(
    'usage',
    'readCurrentProviderUsage',
    { provider, instanceId },
    { signal, key: `usage:current:${provider ?? 'unknown'}:${instanceId ?? 'local'}` }
  );
}

export async function readUsageSummary(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageSummary | null> {
  return await socketClient.call<UsageSummary>('usage', 'readSummary', toQueryArgs(query), {
    signal
  });
}

export async function readUsageBreakdown(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageBreakdownRow[] | null> {
  return await socketClient.call<UsageBreakdownRow[]>(
    'usage',
    'readBreakdown',
    toQueryArgs(query),
    { signal }
  );
}

export async function readUsageProviderSummary(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageProviderSummaryRow[] | null> {
  return await socketClient.call<UsageProviderSummaryRow[]>(
    'usage',
    'readProviderSummary',
    toQueryArgs(query),
    { signal }
  );
}

export async function readUsageDaily(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageDailyRow[] | null> {
  return await socketClient.call<UsageDailyRow[]>('usage', 'readDaily', toQueryArgs(query), {
    signal
  });
}

export async function readUsageDailyTotals(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageDailyTotalsRow[] | null> {
  return await socketClient.call<UsageDailyTotalsRow[]>(
    'usage',
    'readDailyTotals',
    toQueryArgs(query),
    { signal }
  );
}

export async function readUsageTokenBreakdown(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageTokenBreakdown | null> {
  return await socketClient.call<UsageTokenBreakdown>(
    'usage',
    'readTokenBreakdown',
    toQueryArgs(query),
    { signal }
  );
}

export async function readUsageProviderDailyTotals(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageProviderDailyTotalsRow[] | null> {
  return await socketClient.call<UsageProviderDailyTotalsRow[]>(
    'usage',
    'readProviderDailyTotals',
    toQueryArgs(query),
    { signal }
  );
}

export async function readUsageCostInputs(
  query: UsageHistoryQuery = {},
  signal?: AbortSignal
): Promise<UsageCostInputRow[] | null> {
  return await socketClient.call<UsageCostInputRow[]>(
    'usage',
    'readCostInputs',
    toQueryArgs(query),
    { signal }
  );
}

export async function refreshUsageHistory(signal?: AbortSignal): Promise<number | null> {
  const result = await socketClient.call<{ indexed: number }>(
    'usage',
    'refreshHistory',
    {},
    { signal, key: 'usage:refresh-history' }
  );
  return result?.indexed ?? 0;
}

import { providerDirectoryStore } from '@/entities/provider';
import { sessionDirectoryStore } from '@/entities/session';
import { BackendGapError, engineStreamStore, isSocketAbort } from '@/shared/api';
import { preferencesStore } from '@/shared/config';
import { createAbortScope } from '@/shared/lib';
import { watchEngineUsageStream } from '../api/usageSocket.ts';
import { usageHeatmapQuery, usageRangeQuery } from './usageAnalytics.ts';
import {
  USAGE_DISPLAY_SETTING_KEY,
  type UsageDisplayMode
} from './usageCurrent.ts';
import {
  aggregateEngineUsageRecords,
  nanodollarsToMicros,
  parseEngineUsageRecord
} from './usageEngineAggregation.ts';
import { usageService } from './usageService.ts';
import type {
  EngineSessionUsageSnapshot,
  EngineUsageStreamRecord,
  ProviderUsageSnapshot,
  UsageDailyRow,
  UsageDailyTotalsRow,
  UsageProviderDailyTotalsRow,
  UsageProviderSummaryRow,
  UsageRange,
  UsageSummary
} from './usageTypes.ts';

export async function settleUsageRequest<T>(request: Promise<T>): Promise<T> {
  return await request;
}

export const usageState = $state<{
  current: ProviderUsageSnapshot | null;
  currentByProvider: Record<string, ProviderUsageSnapshot>;
  activeSessionUsage: EngineSessionUsageSnapshot | null;
  activeSessionLoading: boolean;
  activeSessionError: string | null;
  summary: UsageSummary | null;
  providerSummary: UsageProviderSummaryRow[];
  providerRollups: Record<'today' | 'yesterday' | '30-days', UsageProviderSummaryRow[]>;
  providerDailyTotals: UsageProviderDailyTotalsRow[];
  daily: UsageDailyRow[];
  dailyTotals: UsageDailyTotalsRow[];
  readonly loading: boolean;
  currentLoading: boolean;
  historyLoading: boolean;
  historyRefreshing: boolean;
  error: string | null;
  unavailableReason: string | null;
  historyGapNote: string | null;
  range: UsageRange;
}>({
  current: null,
  currentByProvider: {},
  activeSessionUsage: null,
  activeSessionLoading: false,
  activeSessionError: null,
  summary: null,
  providerSummary: [],
  providerRollups: { today: [], yesterday: [], '30-days': [] },
  providerDailyTotals: [],
  daily: [],
  dailyTotals: [],
  get loading() {
    return (
      this.currentLoading ||
      this.historyLoading ||
      this.historyRefreshing ||
      this.activeSessionLoading
    );
  },
  currentLoading: false,
  historyLoading: false,
  historyRefreshing: false,
  error: null,
  unavailableReason: null,
  historyGapNote: null,
  range: '30-days'
});

let sessionUsageScope = createAbortScope();
let currentUsageScope = createAbortScope();
let historyScope = createAbortScope();
let activeStreamWatchers = 0;
let stopStreamWatch: (() => void) | null = null;
let watchedMachine: string | null = null;

export function acquireEngineUsageWatch(machine: string | null): () => void {
  if (!machine) return () => {};
  activeStreamWatchers += 1;
  if (watchedMachine !== machine || !stopStreamWatch) {
    stopStreamWatch?.();
    watchedMachine = machine;
    stopStreamWatch = watchEngineUsageStream(machine);
  }
  let released = false;
  return () => {
    if (released) return;
    released = true;
    activeStreamWatchers = Math.max(0, activeStreamWatchers - 1);
    if (activeStreamWatchers === 0) {
      stopStreamWatch?.();
      stopStreamWatch = null;
      watchedMachine = null;
      sessionUsageScope.dispose();
      sessionUsageScope = createAbortScope();
      currentUsageScope.dispose();
      currentUsageScope = createAbortScope();
      historyScope.dispose();
      historyScope = createAbortScope();
    }
  };
}

export function liveEngineUsageRecords(): EngineUsageStreamRecord[] {
  const items = engineStreamStore.topicItems('usage');
  const records: EngineUsageStreamRecord[] = [];
  for (const item of items) {
    if (item.key.kind !== 'usage') continue;
    const parsed = parseEngineUsageRecord(item.key.id, item.value, (sessionId) => {
      const session = sessionDirectoryStore.getById(sessionId);
      return session
        ? { provider: session.provider ?? null, projectId: session.projectId ?? null }
        : null;
    });
    if (parsed) records.push(parsed);
  }
  return records;
}

export function discoveredUsageProviders(): string[] {
  const seen = new Set<string>();
  for (const record of providerDirectoryStore.list) {
    if (record.id.trim()) seen.add(record.id.trim());
  }
  for (const agents of Object.values(providerDirectoryStore.agentsByMachine)) {
    for (const agent of agents) {
      if (agent.id.trim()) seen.add(agent.id.trim());
    }
  }
  for (const row of usageState.providerSummary) {
    if (row.provider.trim()) seen.add(row.provider.trim());
  }
  for (const key of Object.keys(usageState.currentByProvider)) {
    if (key.trim()) seen.add(key.trim());
  }
  return [...seen];
}

export function readUsageDisplayMode(): UsageDisplayMode {
  const stored = preferencesStore.get<string>(USAGE_DISPLAY_SETTING_KEY);
  return stored === 'remaining' ? 'remaining' : 'used';
}

export async function writeUsageDisplayMode(mode: UsageDisplayMode): Promise<void> {
  try {
    await preferencesStore.set(USAGE_DISPLAY_SETTING_KEY, mode);
  } catch {
    // Preference write is best-effort.
  }
}

export function describeUsageError(error: unknown): string {
  if (error instanceof Error) return error.message;
  if (typeof error === 'string') return error;
  return 'Usage history could not be read.';
}

export async function refreshActiveSessionUsage(args: {
  sessionId: string;
  label: string;
  machine?: string | null;
}): Promise<EngineSessionUsageSnapshot | null> {
  const signal = sessionUsageScope.next();
  usageState.activeSessionLoading = true;
  usageState.activeSessionError = null;
  try {
    const totals = await usageService.readEngineEntityUsage(
      {
        entityKind: 'session',
        entityId: args.sessionId,
        ...(args.machine ? { machine: args.machine } : {})
      },
      { signal, key: `engine:usage:session:${args.sessionId}` }
    );
    if (signal.aborted) return null;
    const inputTokens = totals.inputTokens ?? 0;
    const outputTokens = totals.outputTokens ?? 0;
    const cachedTokens = totals.cachedTokens ?? 0;
    const snapshot: EngineSessionUsageSnapshot = {
      entityKind: 'session',
      entityId: args.sessionId,
      label: args.label,
      machine: args.machine ?? null,
      inputTokens,
      outputTokens,
      cachedTokens,
      totalTokens: inputTokens + outputTokens + cachedTokens,
      costMicros: nanodollarsToMicros(totals.costNanodollars),
      toolDurationMs: totals.toolDurationMs ?? 0,
      turnDurationMs: totals.turnDurationMs ?? 0,
      toolCalls: totals.toolCalls ?? 0,
      mcpCalls: totals.mcpCalls ?? 0,
      fetchedAtMs: Date.now()
    };
    usageState.activeSessionUsage = snapshot;
    return snapshot;
  } catch (error) {
    if (signal.aborted || isSocketAbort(error)) return null;
    usageState.activeSessionError = describeUsageError(error);
    return null;
  } finally {
    if (!signal.aborted) usageState.activeSessionLoading = false;
  }
}

export async function refreshCurrentUsage(
  provider: string | null,
  instanceId: string | null
): Promise<ProviderUsageSnapshot | null> {
  if (usageState.currentLoading) return usageState.current;
  usageState.currentLoading = true;
  usageState.error = null;
  const signal = currentUsageScope.next();
  try {
    const providers = provider ? [provider] : discoveredUsageProviders();
    if (providers.length === 0) {
      usageState.unavailableReason = 'No configured providers detected yet.';
      return null;
    }
    const results = await Promise.allSettled(
      providers.map((name) =>
        settleUsageRequest(usageService.readCurrent(name, instanceId ?? 'local', signal))
      )
    );
    if (signal.aborted) return null;
    const snapshots = results.flatMap((result) =>
      result.status === 'fulfilled' && result.value ? [result.value] : []
    );
    if (snapshots.length === 0) {
      const failure = results.find((result) => result.status === 'rejected');
      if (failure?.status === 'rejected') {
        if (failure.reason instanceof BackendGapError) {
          for (const name of providers) {
            usageState.currentByProvider[name] = {
              provider: name,
              account: null,
              instanceId: instanceId ?? 'local',
              state: 'unavailable',
              windows: [],
              capturedAt: Date.now(),
              source: null,
              sourceVersion: null,
              unavailableReason: failure.reason.message
            };
          }
          usageState.unavailableReason = failure.reason.message;
          return null;
        }
        throw failure.reason;
      }
    }
    const current =
      snapshots.find((snapshot) => snapshot.state === 'available') ?? snapshots[0] ?? null;
    for (const snapshot of snapshots) {
      usageState.currentByProvider[snapshot.provider] = snapshot;
    }
    usageState.current = current;
    usageState.unavailableReason =
      current?.state === 'unavailable' ? current.unavailableReason : null;
    return current;
  } catch (error) {
    if (!signal.aborted) usageState.error = describeUsageError(error);
    return null;
  } finally {
    if (!signal.aborted) usageState.currentLoading = false;
  }
}

function applyEngineStreamFallback(range: UsageRange, gapMessage: string): UsageSummary {
  const aggregated = aggregateEngineUsageRecords(liveEngineUsageRecords(), range);
  usageState.summary = aggregated.summary;
  usageState.providerSummary = aggregated.providerSummary;
  usageState.dailyTotals = aggregated.dailyTotals;
  usageState.providerDailyTotals = aggregated.providerDailyTotals;
  usageState.providerRollups = aggregated.providerRollups;
  usageState.historyGapNote = gapMessage;
  return aggregated.summary;
}

export function syncUsageFromLiveEngineStream(): void {
  if (!usageState.historyGapNote && usageState.summary !== null) return;
  const aggregated = aggregateEngineUsageRecords(liveEngineUsageRecords(), usageState.range);
  usageState.summary = aggregated.summary;
  usageState.providerSummary = aggregated.providerSummary;
  usageState.dailyTotals = aggregated.dailyTotals;
  usageState.providerDailyTotals = aggregated.providerDailyTotals;
  usageState.providerRollups = aggregated.providerRollups;
}

async function loadUsageHistory(range: UsageRange): Promise<UsageSummary | null> {
  usageState.historyLoading = true;
  usageState.error = null;
  usageState.range = range;
  const signal = historyScope.next();
  try {
    const query = usageRangeQuery(range);
    const heatmapQuery = usageHeatmapQuery(range);
    const rollupRanges = ['today', 'yesterday', '30-days'] as const;
    const rollupRequests = rollupRanges.map((rollupRange) =>
      usageService.readProviderSummary(
        { ...usageRangeQuery(rollupRange), limit: 20, offset: 0 },
        signal
      )
    );
    const selectedProviderSummary =
      range === 'all'
        ? usageService.readProviderSummary({ ...query, limit: 20, offset: 0 }, signal)
        : rollupRequests[rollupRanges.indexOf(range)];
    const [summary, providerSummary, dailyTotals, providerDailyTotals, ...rollups] =
      await settleUsageRequest(
        Promise.all([
          usageService.readSummary(query, signal),
          selectedProviderSummary,
          usageService.readDailyTotals({ ...heatmapQuery, limit: 42, offset: 0 }, signal),
          usageService.readProviderDailyTotals(
            { ...usageRangeQuery('30-days'), limit: 200, offset: 0 },
            signal
          ),
          ...rollupRequests
        ])
      );
    if (signal.aborted) return null;
    usageState.summary = summary;
    usageState.providerSummary = providerSummary ?? [];
    usageState.dailyTotals = dailyTotals ?? [];
    usageState.providerDailyTotals = providerDailyTotals ?? [];
    usageState.providerRollups = {
      today: rollups[0] ?? [],
      yesterday: rollups[1] ?? [],
      '30-days': rollups[2] ?? []
    };
    usageState.historyGapNote = null;
    return summary;
  } catch (error) {
    if (signal.aborted) return null;
    if (error instanceof BackendGapError) {
      return applyEngineStreamFallback(range, error.message);
    }
    usageState.error = describeUsageError(error);
    return null;
  } finally {
    if (!signal.aborted) usageState.historyLoading = false;
  }
}

export async function refreshUsageHistory(): Promise<UsageSummary | null> {
  const cached = await loadUsageHistory(usageState.range);
  try {
    usageState.historyRefreshing = true;
    await usageService.refreshHistory(historyScope.signal);
    return await loadUsageHistory(usageState.range);
  } catch (error) {
    if (!(error instanceof BackendGapError)) {
      usageState.error = describeUsageError(error);
    }
    return cached;
  } finally {
    usageState.historyRefreshing = false;
  }
}

export async function selectUsageRange(range: UsageRange): Promise<UsageSummary | null> {
  return await loadUsageHistory(range);
}

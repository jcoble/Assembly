/**
 * Pure multi-page history scan over `.NET` `sessions/rail` and `sessions/page`
 * (`open` + `settled` groups), separated from `@/shared/api` so it can be tested directly.
 */

import type {
  HistoryRailCursorDto,
  HistoryRailEntryDto,
  HistoryRailPageDto,
  HistorySessionItemDto
} from '../api/sessionHistorySocket';

export interface HistoryPageResult {
  sessions: HistorySessionItemDto[];
  nextBefore?: number | null;
  nextBeforeId?: string | null;
}

export interface HistoryScanTransport {
  fetchRail(
    args: { limit: number; after?: HistoryRailCursorDto | null },
    options: { signal?: AbortSignal; key?: string }
  ): Promise<HistoryRailPageDto>;
  fetchPage(
    args: { limit: number; group: 'open' | 'settled'; before?: number; beforeId?: string },
    options: { signal?: AbortSignal; key?: string }
  ): Promise<HistoryPageResult>;
}

export interface HistoryScanResult {
  aborted: boolean;
  railEntries: HistoryRailEntryDto[];
  pageItems: HistorySessionItemDto[];
}

export const HISTORY_SCAN_PAGE_LIMIT = 200;

function railCursorKey(cursor: HistoryRailCursorDto): string {
  return JSON.stringify([
    cursor.section,
    cursor.group,
    cursor.repoUrl,
    cursor.header,
    cursor.ordering
  ]);
}

async function fetchAllRailEntries(
  transport: HistoryScanTransport,
  stopSignal?: AbortSignal
): Promise<HistoryRailEntryDto[]> {
  const entries: HistoryRailEntryDto[] = [];
  const seenCursors = new Set<string>();
  let after: HistoryRailCursorDto | null = null;
  while (!stopSignal?.aborted) {
    const page = await transport.fetchRail(
      { limit: HISTORY_SCAN_PAGE_LIMIT, after },
      { signal: stopSignal, key: 'sessionHistory:rail' }
    );
    if (stopSignal?.aborted) return [];
    entries.push(...(page.sessions ?? []));
    const next = page.next ?? null;
    if (!next) break;
    const key = railCursorKey(next);
    if (seenCursors.has(key)) break;
    seenCursors.add(key);
    after = next;
  }
  return entries;
}

async function fetchAllGroupPages(
  transport: HistoryScanTransport,
  group: 'open' | 'settled',
  stopSignal?: AbortSignal
): Promise<HistorySessionItemDto[]> {
  const items: HistorySessionItemDto[] = [];
  const seenCursors = new Set<string>();
  let before: number | undefined;
  let beforeId: string | undefined;
  while (!stopSignal?.aborted) {
    const args: {
      limit: number;
      group: 'open' | 'settled';
      before?: number;
      beforeId?: string;
    } = { limit: HISTORY_SCAN_PAGE_LIMIT, group };
    if (before !== undefined) args.before = before;
    if (beforeId !== undefined) args.beforeId = beforeId;
    const page = await transport.fetchPage(args, {
      signal: stopSignal,
      key: `sessionHistory:page:${group}`
    });
    if (stopSignal?.aborted) return [];
    items.push(...(page.sessions ?? []));
    const nextBefore = page.nextBefore ?? null;
    const nextBeforeId = page.nextBeforeId ?? null;
    if (nextBefore === null) break;
    const key = `${nextBefore}:${nextBeforeId ?? ''}`;
    if (seenCursors.has(key)) break;
    seenCursors.add(key);
    before = nextBefore;
    beforeId = nextBeforeId ?? undefined;
  }
  return items;
}

/**
 * Follows cursors across `sessions/rail` and `sessions/page` (`open` + `settled`) until
 * exhausted, stopping immediately on abort or any non-advancing duplicate cursor.
 */
export async function scanAllHistorySources(
  transport: HistoryScanTransport,
  stopSignal?: AbortSignal
): Promise<HistoryScanResult> {
  if (stopSignal?.aborted) {
    return { aborted: true, railEntries: [], pageItems: [] };
  }
  const [railRes, openPageRes, settledPageRes] = await Promise.allSettled([
    fetchAllRailEntries(transport, stopSignal),
    fetchAllGroupPages(transport, 'open', stopSignal),
    fetchAllGroupPages(transport, 'settled', stopSignal)
  ]);
  if (stopSignal?.aborted) {
    return { aborted: true, railEntries: [], pageItems: [] };
  }
  const railEntries = railRes.status === 'fulfilled' ? railRes.value : [];
  const openItems = openPageRes.status === 'fulfilled' ? openPageRes.value : [];
  const settledItems = settledPageRes.status === 'fulfilled' ? settledPageRes.value : [];
  return {
    aborted: false,
    railEntries,
    pageItems: [...openItems, ...settledItems]
  };
}

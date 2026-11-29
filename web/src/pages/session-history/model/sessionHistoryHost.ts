/**
 * Pure `.NET` Session History data projection + host builder.
 * Combines `sessions/rail`, `sessions/page` (open + settled), `engine/entity`, and
 * `engine/entities` into `HistoryOwnedSession[]` and `SessionLibraryService`.
 */

import type { ProjectRecord } from '@/entities/project';
import {
  fetchSessionHistoryEntities,
  fetchSessionHistoryEntity,
  fetchSessionHistoryPage,
  fetchSessionHistoryRail,
  type HistoryEngineSessionDto,
  type HistoryRailEntryDto,
  type HistorySessionItemDto
} from '../api/sessionHistorySocket';
import type { HistoryOwnedSession, SessionLibraryRecord } from './sessionLibraryModel';
import {
  createSessionLibraryService,
  registerSessionLibraryHost,
  type SessionLibraryService
} from './sessionLibraryService';

function toIsoString(stamp: number | string | null | undefined): string | null {
  if (stamp === null || stamp === undefined) return null;
  if (typeof stamp === 'string') return stamp.trim() || null;
  if (!Number.isFinite(stamp) || stamp <= 0) return null;
  const ms = stamp < 1e12 ? stamp * 1000 : stamp;
  const date = new Date(ms);
  return Number.isNaN(date.getTime()) ? null : date.toISOString();
}

function repoFolderLabel(repoUrl: string | null | undefined, cwd: string): string {
  const fromRepo = (repoUrl ?? '')
    .trim()
    .replace(/\.git$/i, '')
    .split(/[/:]/)
    .filter(Boolean)
    .at(-1);
  if (fromRepo) return fromRepo;
  const fromPath = cwd.split('/').filter(Boolean).at(-1);
  return fromPath || 'No project';
}

function resolveProjectGroup(
  railEntry: HistoryRailEntryDto | undefined,
  pageItem: HistorySessionItemDto | undefined,
  projects: readonly ProjectRecord[],
  cwd: string
): { key: string; label: string } {
  const projectId = pageItem?.projectId ?? null;
  if (projectId) {
    const matched = projects.find((p) => p.id === projectId);
    if (matched) {
      return {
        key: matched.repoKey ? `repo:${matched.repoKey}` : `project:${matched.id}`,
        label: matched.title
      };
    }
  }
  const repoUrl = (railEntry?.repoUrl || pageItem?.repoUrl || '').trim();
  const groupLabel = (railEntry?.group || pageItem?.project || '').trim();
  if (repoUrl) {
    return {
      key: `repo:${repoUrl}`,
      label: groupLabel || repoFolderLabel(repoUrl, cwd)
    };
  }
  if (groupLabel) {
    return { key: `project:${groupLabel}`, label: groupLabel };
  }
  return { key: 'none', label: 'No project' };
}

/** Merges `.NET` `sessions/rail` and `sessions/page` rows into unified HistoryOwnedSession items. */
export function mergeDotnetHistorySessions(
  railEntries: readonly HistoryRailEntryDto[],
  pageItems: readonly HistorySessionItemDto[],
  projects: readonly ProjectRecord[]
): HistoryOwnedSession[] {
  const railById = new Map<string, HistoryRailEntryDto>();
  for (const entry of railEntries) {
    if (entry.kind === 'session' && entry.sessionId) {
      railById.set(entry.sessionId, entry);
    }
  }
  const pageById = new Map<string, HistorySessionItemDto>();
  for (const item of pageItems) {
    const id = item.sessionId || item.id;
    if (id) pageById.set(id, item);
  }

  const allIds = new Set<string>([...railById.keys(), ...pageById.keys()]);
  const out: HistoryOwnedSession[] = [];

  for (const id of allIds) {
    const rail = railById.get(id);
    const item = pageById.get(id);
    const machine = (rail?.machine || item?.machine || '').trim() || 'local';
    const cwd = (item?.checkoutRoot || item?.root || rail?.worktree || '').trim();
    const group = resolveProjectGroup(rail, item, projects, cwd);
    const settledAt = toIsoString(item?.settledAt);
    const completedAt = toIsoString(rail?.completedAt ?? item?.completedAt);
    const lastActivity = toIsoString(rail?.updatedAt ?? item?.updatedAt);
    const running = Boolean(rail?.running || item?.state === 'working' || item?.status === 'working');
    const state: HistoryOwnedSession['state'] = running
      ? 'live'
      : settledAt
        ? 'exited'
        : 'background';

    out.push({
      ownedId: id,
      agent: (rail?.agent || item?.agent || item?.provider || '').trim(),
      icon: rail?.icon ?? null,
      nativeSessionId: item?.acpSessionId ?? null,
      cwd,
      title: (rail?.title || item?.title || '').trim() || id,
      latestTurnPreview: rail?.preview ?? null,
      projectGroupKey: group.key,
      projectGroupLabel: group.label,
      machine,
      model: rail?.model ?? null,
      branch: rail?.branch ?? item?.branch ?? null,
      resumeCommand: rail?.resumeCommand ?? null,
      state,
      runtimeState: running ? 'working' : item?.state ?? null,
      lastActivity,
      completedAt,
      settledAt,
      messageCount: null,
      subagentCount: rail?.subagentCount ?? null
    });
  }

  return out;
}

export async function fetchAllHistoryEntities(
  sessionIds: readonly string[],
  machine: string | null,
  signal?: AbortSignal
): Promise<HistoryEngineSessionDto[]> {
  const items: HistoryEngineSessionDto[] = [];
  let after: string | null = null;
  const seen = new Set<string>();
  while (!signal?.aborted) {
    const page = await fetchSessionHistoryEntities(sessionIds, {
      after,
      machine,
      signal,
      key: `sessionHistory:entities:${machine ?? 'local'}`
    });
    if (signal?.aborted) return [];
    items.push(...(page.items ?? []));
    if (!page.next || seen.has(page.next)) break;
    seen.add(page.next);
    after = page.next;
  }
  return items;
}

export interface SessionHistoryHostOptions {
  getProjects(): readonly ProjectRecord[];
  onOwnedUpdated(sessions: HistoryOwnedSession[]): void;
  onScanningChanged(scanning: boolean): void;
  onOpenOwned(record: SessionLibraryRecord): Promise<void>;
  onDeleteOwned(record: SessionLibraryRecord): Promise<void>;
}

export interface SessionHistoryHostHandle {
  service: SessionLibraryService;
  rescan(stopSignal?: AbortSignal): Promise<void>;
  release(): void;
}

export function createDotnetSessionHistoryHost(
  options: SessionHistoryHostOptions
): SessionHistoryHostHandle {
  let latestOwned: HistoryOwnedSession[] = [];
  let scanGeneration = 0;

  const service = createSessionLibraryService(
    {
      getOwnedSessions: () => latestOwned,
      getAvailableSessions: () => [],
      readSessionEntities: fetchAllHistoryEntities,
      readSessionEntity: async (sessionId, machine, signal) =>
        await fetchSessionHistoryEntity(sessionId, machine, {
          signal,
          key: `sessionHistory:entity:${sessionId}`
        })
    },
    {
      onOpen: options.onOpenOwned,
      onDelete: options.onDeleteOwned
    }
  );

  async function rescan(stopSignal?: AbortSignal): Promise<void> {
    if (stopSignal?.aborted) return;
    const gen = ++scanGeneration;
    options.onScanningChanged(true);
    try {
      const [railRes, openPageRes, settledPageRes] = await Promise.allSettled([
        fetchSessionHistoryRail({ limit: 200 }, { signal: stopSignal, key: 'sessionHistory:rail' }),
        fetchSessionHistoryPage(
          { limit: 200, group: 'open' },
          { signal: stopSignal, key: 'sessionHistory:page:open' }
        ),
        fetchSessionHistoryPage(
          { limit: 200, group: 'settled' },
          { signal: stopSignal, key: 'sessionHistory:page:settled' }
        )
      ]);
      if (stopSignal?.aborted || gen !== scanGeneration) return;
      const railEntries = railRes.status === 'fulfilled' ? (railRes.value.sessions ?? []) : [];
      const openItems = openPageRes.status === 'fulfilled' ? openPageRes.value.sessions : [];
      const settledItems = settledPageRes.status === 'fulfilled' ? settledPageRes.value.sessions : [];
      latestOwned = mergeDotnetHistorySessions(
        railEntries,
        [...openItems, ...settledItems],
        options.getProjects()
      );
      options.onOwnedUpdated(latestOwned);
    } finally {
      if (gen === scanGeneration) {
        options.onScanningChanged(false);
      }
    }
  }

  const releaseHost = registerSessionLibraryHost({ service, rescan });

  return {
    service,
    rescan,
    release(): void {
      scanGeneration += 1;
      service.release();
      releaseHost();
    }
  };
}

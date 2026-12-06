/**
 * Pure multi-page history scan over `.NET` `sessions/rail`, `sessions/page`
 * (`open` + `settled` groups), and `sessions/listProviderConversations`, separated from
 * `@/shared/api` so it can be tested directly.
 */

import type { ProjectRecord } from '@/entities/project';
import type {
  HistoryRailCursorDto,
  HistoryRailEntryDto,
  HistoryRailPageDto,
  HistorySessionItemDto,
  ListProviderConversationsResult,
  ProviderConversationDto
} from '../api/sessionHistorySocket';
import { canonicalCwd, type HistoryProviderSession } from './sessionLibraryModel.ts';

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
  fetchProviderConversations?(
    args: { limit?: number; machine?: string | null },
    options: { signal?: AbortSignal; key?: string }
  ): Promise<ListProviderConversationsResult>;
}

export interface HistoryScanResult {
  aborted: boolean;
  railEntries: HistoryRailEntryDto[];
  pageItems: HistorySessionItemDto[];
  providerConversations: ProviderConversationDto[];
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

async function fetchAllProviderConversations(
  transport: HistoryScanTransport,
  stopSignal?: AbortSignal
): Promise<ProviderConversationDto[]> {
  if (stopSignal?.aborted || !transport.fetchProviderConversations) return [];
  const response = await transport.fetchProviderConversations(
    { limit: HISTORY_SCAN_PAGE_LIMIT },
    { signal: stopSignal, key: 'sessionHistory:providerConversations' }
  );
  if (stopSignal?.aborted) return [];
  return response.sessions ?? [];
}

function toIsoTimestamp(stamp: number | null | undefined): string | null {
  if (stamp === null || stamp === undefined || !Number.isFinite(stamp) || stamp <= 0) return null;
  const ms = stamp < 1e12 ? stamp * 1000 : stamp;
  const date = new Date(ms);
  return Number.isNaN(date.getTime()) ? null : date.toISOString();
}

function folderBasename(normalizedCwd: string): string {
  if (!normalizedCwd) return 'No project';
  if (normalizedCwd === '/') return '/';
  return normalizedCwd.split('/').filter(Boolean).at(-1) || normalizedCwd;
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

function isFilesystemPath(value: string): boolean {
  return value.startsWith('/') || value.startsWith('~/') || /^[A-Za-z]:[\\/]/.test(value);
}

function matchRegisteredProjectByCwd(
  normalizedCwd: string,
  machine: string,
  projects: readonly ProjectRecord[]
): ProjectRecord | null {
  if (!normalizedCwd) return null;
  let best: ProjectRecord | null = null;
  let bestRootLength = -1;
  for (const project of projects) {
    if (!project || project.removedAt) continue;
    const projectMachine = (project.machine || '').trim() || 'local';
    if (projectMachine !== machine) continue;
    const root = canonicalCwd(project.rootPath);
    if (!root) continue;
    const matches =
      normalizedCwd === root ||
      (root === '/' ? normalizedCwd.startsWith('/') : normalizedCwd.startsWith(`${root}/`));
    if (matches && root.length > bestRootLength) {
      best = project;
      bestRootLength = root.length;
    }
  }
  return best;
}

function projectGroupFor(project: ProjectRecord): { key: string; label: string } {
  return {
    key: project.repoKey ? `repo:${project.repoKey}` : `project:${project.id}`,
    label: project.title
  };
}

function resolveProviderProjectGroup(
  normalizedCwd: string,
  machine: string,
  projects: readonly ProjectRecord[]
): { key: string; label: string } {
  if (normalizedCwd) {
    const matched = matchRegisteredProjectByCwd(normalizedCwd, machine, projects);
    if (matched) return projectGroupFor(matched);
    return {
      key: `folder:${normalizedCwd}`,
      label: folderBasename(normalizedCwd)
    };
  }
  return { key: 'none', label: 'No project' };
}

/**
 * Resolves the History project group for an Assembly-owned session consistently with external CLI
 * sessions: registered project IDs and deepest `rootPath` matches win first, filesystem-path
 * `repoUrl` values group under `folder:<canonicalCwd>` instead of splitting from external rows as
 * `repo:<path>`, and real git URLs retain `repo:<url>`.
 */
export function resolveOwnedProjectGroup(input: {
  machine: string;
  projectId?: string | null;
  repoUrl?: string | null;
  groupLabel?: string | null;
  cwd?: string | null;
  projects: readonly ProjectRecord[];
}): { key: string; label: string } {
  const machine = input.machine.trim() || 'local';
  const projectId = input.projectId?.trim() || null;
  if (projectId) {
    const matchedById = input.projects.find((project) => project.id === projectId);
    if (matchedById) return projectGroupFor(matchedById);
  }

  const repoUrl = (input.repoUrl ?? '').trim();
  const groupLabel = (input.groupLabel ?? '').trim();
  const normalizedCwd = canonicalCwd(input.cwd);
  const effectiveCwd = normalizedCwd || (repoUrl && isFilesystemPath(repoUrl) ? canonicalCwd(repoUrl) : '');

  const matchedByRoot = matchRegisteredProjectByCwd(effectiveCwd, machine, input.projects);
  if (matchedByRoot) return projectGroupFor(matchedByRoot);

  if (repoUrl) {
    if (isFilesystemPath(repoUrl)) {
      const folder = canonicalCwd(repoUrl);
      return {
        key: `folder:${folder}`,
        label: groupLabel || folderBasename(folder)
      };
    }
    return {
      key: `repo:${repoUrl}`,
      label: groupLabel || repoFolderLabel(repoUrl, effectiveCwd)
    };
  }

  if (effectiveCwd) {
    return {
      key: `folder:${effectiveCwd}`,
      label: groupLabel || folderBasename(effectiveCwd)
    };
  }

  if (groupLabel) {
    return { key: `project:${groupLabel}`, label: groupLabel };
  }
  return { key: 'none', label: 'No project' };
}

/**
 * Projects discovered `.NET` external provider CLI conversations into `HistoryProviderSession[]`,
 * matching each session's `cwd` against registered `ProjectRecord`s or falling back to a deterministic
 * `folder:<canonicalCwd>` group instead of collapsing unrelated folders into `none`.
 */
export function mapDotnetProviderConversations(
  items: readonly ProviderConversationDto[],
  projects: readonly ProjectRecord[]
): HistoryProviderSession[] {
  const out: HistoryProviderSession[] = [];
  for (const item of items) {
    const id = item?.nativeSessionId?.trim() ?? '';
    const provider = item?.provider?.trim() ?? '';
    if (!id || !provider) continue;

    const machine = (item.machine ?? '').trim() || 'local';
    const normalizedCwd = canonicalCwd(item.cwd);
    const group = resolveProviderProjectGroup(normalizedCwd, machine, projects);
    const resumeCommand = item.resumeCommand?.trim();

    out.push({
      id,
      provider,
      icon: item.icon ?? null,
      machine,
      ownedSessionId: item.ownedSessionId?.trim() || null,
      projectPath: normalizedCwd || item.cwd?.trim() || '',
      projectGroupKey: group.key,
      projectGroupLabel: group.label,
      title: item.title?.trim() || id,
      description: item.latestTurnPreview ?? null,
      model: item.model ?? null,
      branchHint: item.branchHint ?? null,
      lastActivity: toIsoTimestamp(item.updatedAtMs),
      messageCount: item.messageCount ?? null,
      logPath: item.transcriptPath?.trim() || null,
      latestTurnPreview: item.latestTurnPreview ?? null,
      resumeCommands: resumeCommand ? [resumeCommand] : []
    });
  }
  return out;
}

/**
 * Follows cursors across `sessions/rail`, `sessions/page` (`open` + `settled`), and
 * `sessions/listProviderConversations` until exhausted, stopping immediately on abort
 * or any non-advancing duplicate cursor.
 */
export async function scanAllHistorySources(
  transport: HistoryScanTransport,
  stopSignal?: AbortSignal
): Promise<HistoryScanResult> {
  if (stopSignal?.aborted) {
    return { aborted: true, railEntries: [], pageItems: [], providerConversations: [] };
  }
  const [railRes, openPageRes, settledPageRes, providerRes] = await Promise.allSettled([
    fetchAllRailEntries(transport, stopSignal),
    fetchAllGroupPages(transport, 'open', stopSignal),
    fetchAllGroupPages(transport, 'settled', stopSignal),
    fetchAllProviderConversations(transport, stopSignal)
  ]);
  if (stopSignal?.aborted) {
    return { aborted: true, railEntries: [], pageItems: [], providerConversations: [] };
  }
  const railEntries = railRes.status === 'fulfilled' ? railRes.value : [];
  const openItems = openPageRes.status === 'fulfilled' ? openPageRes.value : [];
  const settledItems = settledPageRes.status === 'fulfilled' ? settledPageRes.value : [];
  const providerConversations = providerRes.status === 'fulfilled' ? providerRes.value : [];
  return {
    aborted: false,
    railEntries,
    pageItems: [...openItems, ...settledItems],
    providerConversations
  };
}

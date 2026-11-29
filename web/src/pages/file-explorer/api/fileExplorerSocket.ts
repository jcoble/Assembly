/**
 * Live `.NET` WebSocket adapter for the File Explorer (`pages/file-explorer/`).
 * Uses `files/{owner,list,search,releaseSearch,action}`, `git/checkouts`, and `projects/worktrees`
 * with `expectedOwner` and `expectedSource` guards for both local and remote sessions.
 */

import {
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForTarget
} from '@/entities/git-repository';
import {
  backendGap,
  fetchGitCheckouts,
  fetchProjectWorktrees,
  isSocketAbort,
  releaseFileSearch,
  socketClient,
  type ExpectedSourceDto,
  type FileEntryDto,
  type FileListingDto,
  type FileOwnershipDto
} from '@/shared/api';
import {
  workbenchTargetKey,
  workbenchTargetSessionField,
  type WorkbenchTarget
} from '@/shared/routing';

export interface ExplorerSearchNameMatch {
  path: string;
  name: string;
  isDirectory: boolean;
  relativePath: string;
}

export interface ExplorerSearchPage {
  searchId: string;
  names: ExplorerSearchNameMatch[];
  more: boolean;
  skipped: number;
  truncated: boolean;
}

export interface ExplorerCheckoutOption {
  path: string;
  branch: string;
  isMain?: boolean;
}

export interface ExplorerActionResult {
  state: string;
  path?: string | null;
  error?: { code?: string; message?: string } | null;
}

export type ExplorerFileActionKind =
  | 'createFile'
  | 'createFolder'
  | 'trash'
  | 'rename'
  | 'move'
  | 'copy';

const MAX_DIRECTORY_PAGES = 20;

async function resolveGuard(
  target: WorkbenchTarget,
  expectedOwner?: FileOwnershipDto | null,
  signal?: AbortSignal
): Promise<{ expectedSource?: ExpectedSourceDto; expectedOwner?: FileOwnershipDto }> {
  const expectedSource = await resolveExpectedSourceForTarget(target, signal);
  return {
    ...(expectedSource ? { expectedSource } : {}),
    ...(expectedOwner ? { expectedOwner } : {})
  };
}

/** Resolves the checkout root and owning machine via `.NET` `files/owner`. */
export async function fetchExplorerOwnership(
  target: WorkbenchTarget,
  signal?: AbortSignal
): Promise<FileOwnershipDto> {
  const session = workbenchTargetSessionField(target);
  const key = `files:owner:${workbenchTargetKey(target)}`;
  try {
    const expectedSource = await resolveExpectedSourceForTarget(target, signal);
    return await socketClient.call<FileOwnershipDto>(
      'files',
      'owner',
      { session, ...(expectedSource ? { expectedSource } : {}) },
      { signal, key }
    );
  } catch (error) {
    invalidateExpectedSourceIfStale(error, target.machine);
    throw error;
  }
}

/** Lists one directory (`dir = ''` for root) across `.NET` `files/list` pages. */
export async function listExplorerDirectory(args: {
  target: WorkbenchTarget;
  dir: string;
  includeExcluded: boolean;
  descending?: boolean;
  expectedOwner?: FileOwnershipDto | null;
  signal?: AbortSignal;
}): Promise<{ entries: FileEntryDto[]; truncated: boolean }> {
  const session = workbenchTargetSessionField(args.target);
  const key = `files:list:${workbenchTargetKey(args.target)}:${args.dir}:${args.includeExcluded ? 'all' : 'filtered'}`;
  const entries: FileEntryDto[] = [];
  let cursor: unknown = null;
  let truncated = false;

  try {
    const guard = await resolveGuard(args.target, args.expectedOwner, args.signal);
    for (let pageIndex = 0; pageIndex < MAX_DIRECTORY_PAGES; pageIndex += 1) {
      if (args.signal?.aborted) break;
      const listing = await socketClient.call<FileListingDto>(
        'files',
        'list',
        {
          session,
          dir: args.dir,
          includeExcluded: args.includeExcluded,
          descending: Boolean(args.descending),
          ...(cursor ? { cursor } : {}),
          ...guard
        },
        { signal: args.signal, key }
      );
      if (args.signal?.aborted) break;
      entries.push(...(listing.entries ?? []));
      truncated = Boolean(listing.truncated);
      cursor = listing.nextCursor ?? null;
      if (!cursor) break;
    }
    return { entries, truncated };
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

/** Searches file/folder names under `target` via `.NET` `files/search`. */
export async function searchExplorerNames(args: {
  target: WorkbenchTarget;
  query: string;
  includeExcluded: boolean;
  searchId?: string | null;
  pageSize?: number;
  expectedOwner?: FileOwnershipDto | null;
  signal?: AbortSignal;
}): Promise<ExplorerSearchPage> {
  const session = workbenchTargetSessionField(args.target);
  const key = `files:search:${workbenchTargetKey(args.target)}`;
  try {
    const guard = await resolveGuard(args.target, args.expectedOwner, args.signal);
    const raw = await socketClient.call<ExplorerSearchPage>(
      'files',
      'search',
      {
        session,
        query: args.query,
        mode: 'name',
        includeExcluded: args.includeExcluded,
        ...(args.searchId ? { searchId: args.searchId } : {}),
        pageSize: args.pageSize ?? 50,
        ...guard
      },
      { signal: args.signal, key }
    );
    return {
      searchId: raw.searchId ?? '',
      names: Array.isArray(raw.names) ? raw.names : [],
      more: Boolean(raw.more),
      skipped: typeof raw.skipped === 'number' ? raw.skipped : 0,
      truncated: Boolean(raw.truncated)
    };
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

export async function cancelExplorerSearch(searchId: string): Promise<void> {
  if (!searchId) return;
  try {
    await releaseFileSearch(searchId);
  } catch {
    // Release is best-effort cleanup.
  }
}

/** Runs an atomic checkout-contained file action via `.NET` `files/action`. */
export async function executeExplorerFileAction(args: {
  target: WorkbenchTarget;
  kind: ExplorerFileActionKind;
  path: string;
  destination?: string;
  revision?: string;
  expectedOwner?: FileOwnershipDto | null;
  signal?: AbortSignal;
}): Promise<ExplorerActionResult> {
  const session = workbenchTargetSessionField(args.target);
  try {
    const guard = await resolveGuard(args.target, args.expectedOwner, args.signal);
    const result = await socketClient.call<ExplorerActionResult>(
      'files',
      'action',
      {
        session,
        kind: args.kind,
        path: args.path,
        ...(args.destination !== undefined ? { destination: args.destination } : {}),
        ...(args.revision !== undefined ? { revision: args.revision } : {}),
        ...guard
      },
      { signal: args.signal }
    );
    if (result.state === 'failed') {
      throw new Error(result.error?.message || `File action "${args.kind}" failed.`);
    }
    return result;
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

/** Lists repository checkouts/worktrees for the scope dropdown. */
export async function fetchExplorerCheckouts(
  target: WorkbenchTarget,
  signal?: AbortSignal
): Promise<ExplorerCheckoutOption[]> {
  try {
    const expectedSource = await resolveExpectedSourceForTarget(target, signal);
    const res = await fetchGitCheckouts(workbenchTargetSessionField(target), {
      signal,
      key: `files:checkouts:${workbenchTargetKey(target)}`,
      expectedSource
    });
    return (res.worktrees ?? []).map((wt, index) => ({
      path: wt.path,
      branch: wt.branch ?? '',
      isMain: index === 0
    }));
  } catch (error) {
    if (signal?.aborted || isSocketAbort(error)) return [];
    if (target.projectId) {
      try {
        const fallback = await fetchProjectWorktrees(target.projectId, {
          signal,
          key: `files:project-worktrees:${target.projectId}`
        });
        return (fallback.worktrees ?? []).map((wt) => ({
          path: wt.path,
          branch: wt.branch ?? '',
          isMain: wt.isMain
        }));
      } catch {
        return [];
      }
    }
    return [];
  }
}

/** Native OS "Reveal in Finder / File Manager" IPC is not wired in `.NET`/host yet. */
export async function revealExplorerPathInFileManager(_path: string): Promise<never> {
  return backendGap('nativeHost', 'revealInFinder', 'shell/files/components/FilesPanel.svelte');
}

/** Live filesystem push watcher topic is not exposed in `.NET` yet. */
export async function subscribeExplorerWatchPushStream(_root: string): Promise<never> {
  return backendGap('files', 'watchPushStream', 'shell/files/components/fileTreeWatch.ts');
}

/** Switching a session's active checkout directly from the Files inspection banner. */
export async function applySessionCheckoutFromFiles(_folder: string): Promise<never> {
  return backendGap('files', 'useSessionCheckout', 'shell/files/components/FilesPanel.svelte');
}

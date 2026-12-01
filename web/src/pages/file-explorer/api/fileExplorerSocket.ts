/**
 * Minimal `.NET` WebSocket helpers retained for the thin `FileExplorerPage` hybrid host:
 * repository worktree/checkout list for the optional checkout scope selector.
 */

import { resolveExpectedSourceForTarget } from '@/entities/git-repository';
import {
  backendGap,
  fetchGitCheckouts,
  fetchProjectWorktrees,
  isSocketAbort
} from '@/shared/api';
import {
  workbenchTargetKey,
  workbenchTargetSessionField,
  type WorkbenchTarget
} from '@/shared/routing';

export interface ExplorerCheckoutOption {
  path: string;
  branch: string;
  isMain?: boolean;
}

/** Lists repository checkouts/worktrees for the optional checkout selector bar. */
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

/** Switching a session's active checkout directly from the Files inspection banner. */
export async function applySessionCheckoutFromFiles(_folder: string): Promise<never> {
  return backendGap('files', 'useSessionCheckout', 'pages/file-explorer/ui/FileExplorerPage.svelte');
}

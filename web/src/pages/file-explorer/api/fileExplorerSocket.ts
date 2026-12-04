/**
 * Minimal `.NET` WebSocket helpers for the `FileExplorerPage` hybrid host.
 * `git/checkouts` accepts `FolderView` (`view:...`) without `expectedSource`.
 */

import { resolveExpectedSourceForTarget } from '@/entities/git-repository';
import { fetchGitCheckouts, fetchProjectWorktrees, isSocketAbort } from '@/shared/api';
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

/** Lists non-prunable repository checkouts/worktrees for a session or folder-view target. */
export async function fetchExplorerCheckouts(
  target: WorkbenchTarget,
  signal?: AbortSignal
): Promise<ExplorerCheckoutOption[]> {
  try {
    const expectedSource =
      target.kind === 'session' ? await resolveExpectedSourceForTarget(target, signal) : null;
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
        return (fallback.worktrees ?? [])
          .filter((wt) => !wt.prunable && !wt.isBare)
          .map((wt) => ({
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

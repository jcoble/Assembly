/**
 * Page-scoped .NET WebSocket adapters for Worktrees: live `worktrees/list`, `projects/worktrees`,
 * and `git/status` reads, plus typed `backendGap()` functions for actions `.NET` does not yet expose.
 */

import {
  backendGap,
  fetchGitStatus,
  fetchProjectWorktrees,
  isSocketAbort,
  listSessionWorktrees
} from '@/shared/api';
import { workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';
import type { WorktreeAgentPrompt } from '../model/worktreeAgentPrompts';
import {
  mapWorktreeDtoToProjectWorktree,
  type ProjectWorktree,
  type ProjectWorktreeActionResult,
  type ProjectWorktreeArchiveResult,
  type WorktreeRepositorySummary
} from '../model/worktreeRecord';

export const REMOTE_UNLINKED_MESSAGE =
  'This remote session is not attached to a registered project yet.';

/**
 * Lists worktrees for `target` via `.NET` `worktrees/list` (local session or folder-view)
 * or `projects/worktrees` (remote session or fallback when a session folder is not materialized yet).
 * Returns `null` when a remote session has no linked project.
 */
export async function fetchTargetWorktrees(
  target: WorkbenchTarget,
  repoName: string,
  signal?: AbortSignal
): Promise<ProjectWorktree[] | null> {
  if (target.kind === 'session' && target.machine !== 'local') {
    if (!target.projectId) return null;
    const res = await fetchProjectWorktrees(target.projectId, { signal, key: 'worktrees:list' });
    return (res.worktrees ?? []).map((dto) => mapWorktreeDtoToProjectWorktree(dto, repoName));
  }

  try {
    const res = await listSessionWorktrees(workbenchTargetSessionField(target), {
      signal,
      key: 'worktrees:list'
    });
    return (res.worktrees ?? []).map((dto) => mapWorktreeDtoToProjectWorktree(dto, repoName));
  } catch (error) {
    if (signal?.aborted || isSocketAbort(error)) throw error;
    if (target.projectId) {
      const res = await fetchProjectWorktrees(target.projectId, { signal, key: 'worktrees:list' });
      return (res.worktrees ?? []).map((dto) => mapWorktreeDtoToProjectWorktree(dto, repoName));
    }
    throw error;
  }
}

/**
 * Reads ahead/behind counts for the active checkout via `.NET` `git/status`.
 * Losing this optional read only omits the remote standing line for that checkout.
 */
export async function fetchTargetCheckoutSummaries(
  target: WorkbenchTarget,
  checkoutPath: string,
  signal?: AbortSignal
): Promise<WorktreeRepositorySummary[]> {
  if (!checkoutPath) return [];
  try {
    const status = await fetchGitStatus(workbenchTargetSessionField(target), {
      signal,
      key: 'worktrees:git-status'
    });
    return [
      {
        path: checkoutPath,
        ahead: status.ahead ?? 0,
        behind: status.behind ?? 0,
        hasUpstream: Boolean(status.hasUpstream),
        error: null
      }
    ];
  } catch (error) {
    if (signal?.aborted || isSocketAbort(error)) throw error;
    return [];
  }
}

/** Removing or pruning a worktree is not wired in `.NET` yet. */
export async function removeWorktreeEntry(
  _root: string,
  _path: string,
  _force = false
): Promise<ProjectWorktreeActionResult> {
  return backendGap('worktrees', 'remove', 'shell/worktrees/worktreesBackend.ts');
}

/** Archiving a worktree backup is not wired in `.NET` yet. */
export async function archiveWorktreeEntry(
  _root: string,
  _path: string
): Promise<ProjectWorktreeArchiveResult> {
  return backendGap('worktrees', 'archive', 'shell/worktrees/worktreesBackend.ts');
}

/** Utility-model single-worktree inspection is not wired in `.NET` yet. */
export async function inspectWorktreeWithHelper(_facts: string): Promise<string> {
  return backendGap('worktrees', 'inspectHelper', 'shell/panels/worktrees/WorktreesPanel.svelte');
}

/**
 * Starting a worktree cleanup agent session with an initial prompt is not wired in `.NET` yet
 * (Chat `send/*` is owned by native GPUIKit `SessionPane`).
 */
export async function startWorktreeAgentSession(_request: WorktreeAgentPrompt): Promise<string> {
  return backendGap('worktrees', 'startAgentSession', 'shell/panels/worktrees/WorktreesPanel.svelte');
}

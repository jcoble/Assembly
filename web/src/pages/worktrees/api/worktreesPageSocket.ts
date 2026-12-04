/**
 * Page-scoped .NET WebSocket adapters for Worktrees: live `worktrees/list`, `projects/worktrees`,
 * `git/status`, `worktrees/remove`, `worktrees/archive`, `worktrees/inspectHelper`, and
 * `worktrees/startAgentSession` across local and remote repositories.
 */

import {
  archiveSessionWorktree,
  fetchGitStatus,
  fetchProjectWorktrees,
  inspectWorktreeHelper,
  isSocketAbort,
  listSessionWorktrees,
  removeSessionWorktree,
  resolveSessionSource,
  startWorktreeSession,
  type WorktreeTargetSourceDto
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

export interface WorktreeMutationOptions {
  target?: WorkbenchTarget | null;
  repoName?: string;
  signal?: AbortSignal;
}

async function resolveTargetSource(
  target: WorkbenchTarget | null | undefined,
  signal?: AbortSignal
): Promise<WorktreeTargetSourceDto | null> {
  if (!target || target.machine === 'local') return null;
  return await resolveSessionSource(target.machine, { signal });
}

function defaultRepoName(root: string, explicit?: string): string {
  if (explicit?.trim()) return explicit.trim();
  const trimmed = root.replace(/[\\/]+$/, '');
  const slash = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  return (slash >= 0 ? trimmed.slice(slash + 1) : trimmed) || 'repository';
}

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
  if (target.machine !== 'local') {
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
    const expectedSource =
      target.kind === 'session' ? await resolveTargetSource(target, signal) : null;
    const status = await fetchGitStatus(workbenchTargetSessionField(target), {
      signal,
      key: 'worktrees:git-status',
      expectedSource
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

/** Removes or clears a single worktree entry via `.NET` `worktrees/remove` (local or remote). */
export async function removeWorktreeEntry(
  root: string,
  path: string,
  force = false,
  options: WorktreeMutationOptions = {}
): Promise<ProjectWorktreeActionResult> {
  const { target, signal } = options;
  const expectedSource = await resolveTargetSource(target, signal);
  const res = await removeSessionWorktree(
    {
      path,
      force,
      root,
      session: target ? workbenchTargetSessionField(target) : null,
      projectId: target?.projectId ?? null,
      expectedSource
    },
    { signal }
  );
  const repoName = defaultRepoName(root, options.repoName);
  return {
    message: res.message,
    worktrees: (res.worktrees ?? []).map((dto) => mapWorktreeDtoToProjectWorktree(dto, repoName))
  };
}

/** Archives a worktree snapshot cleanly before removal via `.NET` `worktrees/archive` (local or remote). */
export async function archiveWorktreeEntry(
  root: string,
  path: string,
  options: WorktreeMutationOptions = {}
): Promise<ProjectWorktreeArchiveResult> {
  const { target, signal } = options;
  const expectedSource = await resolveTargetSource(target, signal);
  const res = await archiveSessionWorktree(
    {
      path,
      root,
      session: target ? workbenchTargetSessionField(target) : null,
      projectId: target?.projectId ?? null,
      expectedSource
    },
    { signal }
  );
  const repoName = defaultRepoName(root, options.repoName);
  return {
    message: res.message,
    archivePath: res.archivePath,
    worktrees: (res.worktrees ?? []).map((dto) => mapWorktreeDtoToProjectWorktree(dto, repoName))
  };
}

/** Runs the configured utility helper model on one worktree's facts via `.NET` `worktrees/inspectHelper`. */
export async function inspectWorktreeWithHelper(
  facts: string,
  options: { target?: WorkbenchTarget | null; signal?: AbortSignal } = {}
): Promise<string> {
  const { target, signal } = options;
  const res = await inspectWorktreeHelper(
    {
      facts,
      session: target ? workbenchTargetSessionField(target) : null
    },
    { signal }
  );
  return res.answer;
}

/** Starts a new coding agent session anchored to the chosen worktree checkout path via `.NET` `worktrees/startAgentSession`. */
export async function startWorktreeAgentSession(
  request: WorktreeAgentPrompt,
  options: { target?: WorkbenchTarget | null; signal?: AbortSignal } = {}
): Promise<string> {
  const { target, signal } = options;
  const expectedSource = await resolveTargetSource(target, signal);
  const res = await startWorktreeSession(
    {
      title: request.title,
      prompt: request.prompt,
      cwd: request.cwd,
      projectPath: request.projectPath,
      session: target ? workbenchTargetSessionField(target) : null,
      projectId: target?.projectId ?? null,
      expectedSource
    },
    { signal }
  );
  return res.sessionId;
}

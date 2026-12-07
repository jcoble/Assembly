/**
 * worktreeManagerActions.ts — Worktrees panel activation, refresh, and mutation orchestration.
 * Ported from mac-command-bar/tauri-svelte-preview/src/lib/shell/worktrees/worktreeManagerService.ts,
 * wired to `.NET` WebSocket endpoints via `worktreesPageSocket.ts` and `AbortScope`.
 */

import { isSocketAbort } from '@/shared/api';
import { createAbortScope, presentError } from '@/shared/lib';
import {
  workbenchSignalsStore,
  workbenchTargetKey,
  type WorkbenchTarget
} from '@/shared/routing';
import {
  archiveWorktreeEntry,
  fetchTargetCheckoutSummaries,
  fetchTargetWorktrees,
  REMOTE_UNLINKED_MESSAGE,
  removeWorktreeEntry
} from '../api/worktreesPageSocket';
import { worktreeFolderName, type WorktreeSessionInput } from './worktreeManagerRows';
import {
  applyWorktreeLoad,
  beginWorktreeAction,
  beginWorktreeLoad,
  cancelWorktreeLoad,
  failWorktreeAction,
  failWorktreeLoad,
  finishWorktreeAction,
  markWorktreesUnavailable,
  setWorktreeManagerInput,
  worktreeManager
} from './worktreeManagerStore.svelte';
import {
  createWorktreeActivator,
  createWorktreeRefreshController,
  type WorktreeRefreshController
} from './worktreeRefreshController';

export const NO_PROJECT_MESSAGE =
  'Pick a session and this will show the worktrees of the repository it belongs to.';

interface WorktreeActivationInput {
  target: WorkbenchTarget | null;
  root: string | null;
  projectName?: string;
  sessions: WorktreeSessionInput[];
  connected: boolean;
}

let refreshController: WorktreeRefreshController = buildController();

function buildController(): WorktreeRefreshController {
  return createWorktreeRefreshController({
    fetchWorktrees: fetchTargetWorktrees,
    fetchSummaries: fetchTargetCheckoutSummaries,
    remoteUnlinkedMessage: REMOTE_UNLINKED_MESSAGE,
    createScope: createAbortScope,
    isAbort: isSocketAbort,
    formatError: (error) => presentError(error).summary
  });
}

const activator = createWorktreeActivator<WorktreeActivationInput>({
  isActivated: () => worktreeManager.activated,
  targetKey: workbenchTargetKey,
  applyInput: setWorktreeManagerInput,
  refresh: () => {
    void refreshWorktrees();
  },
  cancel: () => {
    refreshController.cancel();
    cancelWorktreeLoad(worktreeManager.requestId);
  }
});

export function activateWorktrees(input: WorktreeActivationInput): void {
  activator.activate(input);
}

export async function refreshWorktrees(): Promise<void> {
  const ticket = beginWorktreeLoad();
  const target = worktreeManager.target;
  const root = (worktreeManager.root ?? '').trim();

  if (!target) {
    refreshController.cancel();
    markWorktreesUnavailable(ticket, NO_PROJECT_MESSAGE);
    return;
  }

  const repoName = worktreeManager.projectName || worktreeFolderName(root) || 'repository';
  const outcome = await refreshController.run({ target, root, repoName });

  if (outcome.status === 'aborted') {
    cancelWorktreeLoad(ticket);
    return;
  }
  if (outcome.status === 'unavailable') {
    markWorktreesUnavailable(ticket, outcome.reason);
    return;
  }
  if (outcome.status === 'error') {
    failWorktreeLoad(ticket, outcome.message);
    return;
  }
  applyWorktreeLoad(ticket, outcome.worktrees, outcome.repositories);
}

export async function removeWorktree(path: string, force = false): Promise<void> {
  const root = (worktreeManager.root ?? '').trim();
  if (!root || !path) return;
  beginWorktreeAction(path, force ? 'force-remove' : 'remove');
  try {
    const repoName = worktreeManager.projectName || worktreeFolderName(root) || 'repository';
    const result = await removeWorktreeEntry(root, path, force, {
      target: worktreeManager.target,
      repoName
    });
    finishWorktreeAction(result.message, result.worktrees);
    workbenchSignalsStore.bumpGitWorkingCopy();
  } catch (error) {
    failWorktreeAction(`The worktree was not removed: ${presentError(error).summary}`);
  }
}

export async function clearWorktreeEntry(path: string, branch: string): Promise<void> {
  const root = (worktreeManager.root ?? '').trim();
  if (!root || !path) return;
  beginWorktreeAction(path, 'clear');
  try {
    const repoName = worktreeManager.projectName || worktreeFolderName(root) || 'repository';
    const result = await removeWorktreeEntry(root, path, false, {
      target: worktreeManager.target,
      repoName
    });
    const cleared = `Cleared git’s record of “${branch}”. Nothing on disk was touched.`;
    finishWorktreeAction(
      worktreeManager.pruneSingleRowSupport === 'available'
        ? result.message
        : `${cleared} This app build clears them together, so any other row whose folder was gone is cleared too.`,
      result.worktrees
    );
    workbenchSignalsStore.bumpGitWorkingCopy();
  } catch (error) {
    failWorktreeAction(`Nothing was cleared: ${presentError(error).summary}`);
  }
}

export async function archiveWorktree(path: string): Promise<void> {
  const root = (worktreeManager.root ?? '').trim();
  if (!root || !path) return;
  beginWorktreeAction(path, 'archive');
  try {
    const repoName = worktreeManager.projectName || worktreeFolderName(root) || 'repository';
    const result = await archiveWorktreeEntry(root, path, {
      target: worktreeManager.target,
      repoName
    });
    finishWorktreeAction(`${result.message} The backup is in ${result.archivePath}.`, result.worktrees);
    workbenchSignalsStore.bumpGitWorkingCopy();
  } catch (error) {
    failWorktreeAction(`Nothing was backed up: ${presentError(error).summary}`);
  }
}

export function disposeWorktrees(): void {
  refreshController.dispose();
  refreshController = buildController();
  activator.reset();
  cancelWorktreeLoad(worktreeManager.requestId);
}

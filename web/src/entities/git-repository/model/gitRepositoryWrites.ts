import {
  addGitRemote,
  applyGitStash,
  commitGitChanges,
  createGitBranch,
  discardGitPaths,
  initGitRepository,
  launchGitOperation,
  stageGitPaths,
  stashGitChanges,
  unstageGitPaths,
  type ExpectedSourceDto,
  type GitChangedFileDto,
  type GitOperationHandle,
  type GitStatusDto,
  type GitWriteResultDto
} from '@/shared/api';
import { workbenchSignalsStore, type WorkbenchTarget } from '@/shared/routing';
import { createGitAmend } from './gitAmend';
import {
  describeGitError,
  isGitFileUntracked,
  type GitActionKind,
  type GitPanelState
} from './gitPanelStore.svelte';
import { startCheckoutBranchSwitch, type BranchSwitchHandle } from './gitSessionBranchSwitch';
import {
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForTarget
} from './gitSourceGuard';
import type { GitStashItem } from './gitStatusEntry';

export interface GitRepositoryWriteContext {
  state: GitPanelState;
  applyStatusDto: (dto: GitStatusDto, target: WorkbenchTarget | null) => void;
  refresh: () => Promise<void>;
  refreshStatus: () => Promise<void>;
  refreshHistory: () => Promise<void>;
  listStashes: (signal?: AbortSignal) => Promise<GitStashItem[] | null>;
}

export function createGitRepositoryWrites(ctx: GitRepositoryWriteContext) {
  const { state } = ctx;
  const amend = createGitAmend(state);
  let activeOperation: GitOperationHandle | null = null;
  let activeBranchSwitch: BranchSwitchHandle | null = null;

  function stopAsyncHandles(): void {
    activeOperation?.dispose();
    activeOperation = null;
    activeBranchSwitch?.dispose();
    activeBranchSwitch = null;
  }

  function expectedCheckoutRoot(): string | undefined {
    return state.status?.checkoutRoot ?? state.root ?? undefined;
  }

  async function expectedSourceForCurrent(): Promise<ExpectedSourceDto | null> {
    return await resolveExpectedSourceForTarget(state.target);
  }

  function beginAction(kind: GitActionKind, progressMessage: string): boolean {
    if (!state.sessionField || state.actionBusy !== '') return false;
    state.actionBusy = kind;
    state.actionError = '';
    state.actionStatus = progressMessage;
    return true;
  }

  function finishAction(statusMessage = '', errorMessage = ''): void {
    state.actionBusy = '';
    state.actionStatus = statusMessage;
    state.actionError = errorMessage;
  }

  async function runWrite(
    kind: GitActionKind,
    progressMessage: string,
    fallbackError: string,
    exec: (expectedSource: ExpectedSourceDto | null) => Promise<GitWriteResultDto>,
    options: { refreshHistoryAfter?: boolean } = {}
  ): Promise<boolean> {
    const target = state.target;
    const targetKey = state.targetKey;
    if (!beginAction(kind, progressMessage)) return false;
    try {
      const expectedSource = await expectedSourceForCurrent();
      if (state.targetKey !== targetKey) return false;
      const result = await exec(expectedSource);
      if (state.targetKey !== targetKey) return false;
      ctx.applyStatusDto(result.status, target);
      workbenchSignalsStore.bumpGitWorkingCopy();
      finishAction(result.message || '', '');
      if (options.refreshHistoryAfter) void ctx.refreshHistory();
      return true;
    } catch (error) {
      invalidateExpectedSourceIfStale(error, target?.machine);
      if (state.targetKey !== targetKey) return false;
      finishAction('', describeGitError(error, fallbackError));
      return false;
    }
  }

  function launchLongOperation(
    kind: GitActionKind,
    action: 'fetch' | 'pull' | 'push' | 'publish' | 'draftCommitMessage',
    progressMessage: string,
    args: Record<string, unknown>,
    onSucceeded?: (result: unknown) => void
  ): void {
    const targetKey = state.targetKey;
    const sessionField = state.sessionField;
    if (!sessionField || !beginAction(kind, progressMessage)) return;
    stopAsyncHandles();

    void (async () => {
      try {
        const expectedSource = await expectedSourceForCurrent();
        if (state.targetKey !== targetKey) return;
        activeOperation = launchGitOperation({
          action,
          session: sessionField,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot(),
          args,
          onComplete(status) {
            activeOperation = null;
            if (state.targetKey !== targetKey) return;
            if (status.state === 'succeeded') {
              onSucceeded?.(status.result);
              if (action !== 'draftCommitMessage') {
                const resultObj =
                  status.result && typeof status.result === 'object'
                    ? (status.result as { message?: unknown; status?: GitStatusDto })
                    : null;
                if (resultObj?.status) ctx.applyStatusDto(resultObj.status, state.target);
                const messageText =
                  typeof status.result === 'string' && status.result.trim() !== ''
                    ? status.result.trim()
                    : typeof resultObj?.message === 'string' && resultObj.message.trim() !== ''
                      ? resultObj.message.trim()
                      : `${action[0].toUpperCase()}${action.slice(1)} complete.`;
                finishAction(messageText, '');
                workbenchSignalsStore.bumpGitWorkingCopy();
                void ctx.refresh();
              }
            } else if (status.state === 'cancelled') {
              finishAction('Cancelled.', '');
            } else {
              invalidateExpectedSourceIfStale(status.error, state.target?.machine);
              finishAction('', status.error || `Git ${action} did not finish.`);
              void ctx.refreshStatus();
            }
          },
          onTransportError(message) {
            activeOperation = null;
            invalidateExpectedSourceIfStale(message, state.target?.machine);
            if (state.targetKey !== targetKey) return;
            finishAction('', message);
            void ctx.refreshStatus();
          }
        });
      } catch (error) {
        invalidateExpectedSourceIfStale(error, state.target?.machine);
        if (state.targetKey !== targetKey) return;
        finishAction('', describeGitError(error, `Could not start ${action}.`));
      }
    })();
  }

  async function checkoutBranch(name: string, create: boolean): Promise<boolean> {
    const trimmed = name.trim();
    const target = state.target;
    const targetKey = state.targetKey;
    if (!trimmed || !target) return false;
    const verb = create ? `Creating ${trimmed}…` : `Switching to ${trimmed}…`;
    if (!beginAction('branch', verb)) return false;
    stopAsyncHandles();
    try {
      const expectedSource = await expectedSourceForCurrent();
      if (state.targetKey !== targetKey) return false;
      activeBranchSwitch = startCheckoutBranchSwitch({
        target,
        name: trimmed,
        create,
        expectedHead: state.status?.head ?? null,
        expectedSource,
        callbacks: {
          onSuccess(message, writeResult) {
            activeBranchSwitch = null;
            if (state.targetKey !== targetKey) return;
            if (writeResult?.status) ctx.applyStatusDto(writeResult.status, target);
            finishAction(message, '');
            workbenchSignalsStore.bumpGitWorkingCopy();
            void ctx.refresh();
          },
          onError(message) {
            activeBranchSwitch = null;
            invalidateExpectedSourceIfStale(message, target.machine);
            if (state.targetKey !== targetKey) return;
            finishAction('', message);
          }
        }
      });
      return true;
    } catch (error) {
      invalidateExpectedSourceIfStale(error, target.machine);
      if (state.targetKey !== targetKey) return false;
      finishAction('', describeGitError(error, create ? 'Could not create branch.' : 'Could not switch branch.'));
      return false;
    }
  }

  return {
    stopAsyncHandles,

    async stagePaths(paths: string[]): Promise<boolean> {
      if (paths.length === 0) return false;
      return await runWrite('stage', 'Staging…', 'Could not stage files.', (expectedSource) =>
        stageGitPaths({
          session: state.sessionField,
          paths,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async stageAll(): Promise<boolean> {
      const fingerprint = state.status?.fingerprint;
      return await runWrite('stage', 'Staging all changes…', 'Could not stage all changes.', (expectedSource) =>
        stageGitPaths({
          session: state.sessionField,
          expectedFingerprint: fingerprint,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async unstagePaths(paths: string[]): Promise<boolean> {
      if (paths.length === 0) return false;
      return await runWrite('unstage', 'Unstaging…', 'Could not unstage files.', (expectedSource) =>
        unstageGitPaths({
          session: state.sessionField,
          paths,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async unstageAll(): Promise<boolean> {
      const fingerprint = state.status?.fingerprint;
      return await runWrite('unstage', 'Unstaging all changes…', 'Could not unstage all changes.', (expectedSource) =>
        unstageGitPaths({
          session: state.sessionField,
          expectedFingerprint: fingerprint,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async commit(message?: string): Promise<boolean> {
      const text = (message ?? state.commitMessage).trim();
      if (!text) {
        state.actionError = 'Write a commit message first.';
        return false;
      }
      const ok = await runWrite(
        'commit',
        'Committing…',
        'Could not commit changes.',
        (expectedSource) =>
          commitGitChanges({
            session: state.sessionField,
            message: text,
            amend: false,
            expectedHead: state.status?.head ?? null,
            expectedSource,
            expectedCheckoutRoot: expectedCheckoutRoot()
          }),
        { refreshHistoryAfter: true }
      );
      if (ok) amend.finish();
      return ok;
    },

    setAmend(on: boolean): void {
      amend.set(on);
    },

    async amendCommit(message?: string): Promise<boolean> {
      const text = amend.messageFor(message ?? state.commitMessage).trim();
      const ok = await runWrite(
        'amend',
        'Amending commit…',
        'Could not amend the last commit.',
        (expectedSource) =>
          commitGitChanges({
            session: state.sessionField,
            message: text,
            amend: true,
            expectedHead: state.status?.head ?? null,
            expectedSource,
            expectedCheckoutRoot: expectedCheckoutRoot()
          }),
        { refreshHistoryAfter: true }
      );
      if (ok) amend.finish();
      return ok;
    },

    async discardPaths(paths: string[]): Promise<boolean> {
      if (paths.length === 0) return false;
      const byPath = new Map((state.status?.files ?? []).map((f) => [f.relativePath, f]));
      const tracked: string[] = [];
      const untracked: string[] = [];
      const expected: GitChangedFileDto[] = [];
      for (const path of paths) {
        const entry = byPath.get(path);
        if (!entry) continue;
        expected.push(entry.raw);
        if (isGitFileUntracked(entry)) untracked.push(path);
        else tracked.push(path);
      }
      if (expected.length === 0) return false;
      return await runWrite('discard', 'Discarding changes…', 'Could not discard changes.', (expectedSource) =>
        discardGitPaths({
          session: state.sessionField,
          tracked,
          untracked,
          expected,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async discardAll(includeUntracked: boolean): Promise<boolean> {
      const fingerprint = state.status?.fingerprint;
      if (!fingerprint) return false;
      return await runWrite('discard', 'Discarding all changes…', 'Could not discard changes.', (expectedSource) =>
        discardGitPaths({
          session: state.sessionField,
          expectedFingerprint: fingerprint,
          includeUntracked,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async createBranch(name: string, checkout = true): Promise<boolean> {
      if (checkout) return await checkoutBranch(name, true);
      const trimmed = name.trim();
      if (!trimmed || !state.target) return false;
      return await runWrite(
        'branch',
        `Creating ${trimmed}…`,
        'Could not create branch.',
        (expectedSource) =>
          createGitBranch({
            session: state.sessionField,
            name: trimmed,
            create: true,
            expectedHead: state.status?.head ?? null,
            expectedSource,
            expectedCheckoutRoot: expectedCheckoutRoot()
          }),
        { refreshHistoryAfter: true }
      );
    },

    async switchBranch(name: string): Promise<boolean> {
      return await checkoutBranch(name, false);
    },

    async stashChanges(includeUntracked = true, message = ''): Promise<boolean> {
      return await runWrite('stash', 'Stashing changes…', 'Could not stash changes.', (expectedSource) =>
        stashGitChanges({
          session: state.sessionField,
          includeUntracked,
          message,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async popStash(shaOrIndex: string | number | null = null): Promise<boolean> {
      let sha = typeof shaOrIndex === 'string' && shaOrIndex.trim() !== '' ? shaOrIndex.trim() : '';
      if (!sha) {
        const stashes = await ctx.listStashes();
        const idx = typeof shaOrIndex === 'number' ? shaOrIndex : 0;
        sha = stashes?.[idx]?.sha ?? '';
      }
      if (!sha) {
        state.actionError = 'No saved stash was found to pop.';
        return false;
      }
      return await runWrite('stash', 'Popping stash…', 'Could not pop stash.', (expectedSource) =>
        applyGitStash({
          session: state.sessionField,
          sha,
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    runRemoteAction(action: 'fetch' | 'pull' | 'push'): void {
      const label = action === 'fetch' ? 'Fetching…' : action === 'pull' ? 'Pulling…' : 'Pushing…';
      const args: Record<string, unknown> =
        action === 'fetch' ? {} : { expectedBranch: state.status?.branch ?? '' };
      launchLongOperation(action, action, label, args);
    },

    publishBranch(expectedTargetKey: string, expectedBranch: string, remote: string): void {
      if (state.targetKey !== expectedTargetKey) return;
      launchLongOperation('publish', 'publish', `Publishing ${expectedBranch}…`, {
        expectedBranch,
        remote
      });
    },

    draftCommitMessage(): void {
      launchLongOperation('draft', 'draftCommitMessage', 'Drafting commit message…', {}, (result) => {
        const drafted = typeof result === 'string' ? result.trim() : '';
        if (drafted !== '') {
          state.commitMessage = drafted;
          finishAction('Commit message drafted.', '');
        } else {
          finishAction('', 'The helper returned an empty commit message.');
        }
      });
    },

    cancelOperation(): void {
      if (activeOperation) {
        activeOperation.cancel();
        return;
      }
      if (activeBranchSwitch) {
        activeBranchSwitch.dispose();
        activeBranchSwitch = null;
        finishAction('Cancelled.', '');
      }
    },

    async addRemote(expectedTargetKey: string, name: string, url: string): Promise<boolean> {
      if (state.targetKey !== expectedTargetKey) return false;
      return await runWrite('branch', `Adding remote ${name}…`, 'Could not add remote.', (expectedSource) =>
        addGitRemote({
          session: state.sessionField,
          name: name.trim(),
          url: url.trim(),
          expectedSource,
          expectedCheckoutRoot: expectedCheckoutRoot()
        })
      );
    },

    async initRepository(): Promise<boolean> {
      return await runWrite(
        'init',
        'Initializing git repository…',
        'Could not initialize git repository.',
        (expectedSource) =>
          initGitRepository(state.sessionField, {
            expectedSource,
            expectedCheckoutRoot: expectedCheckoutRoot()
          }),
        { refreshHistoryAfter: true }
      );
    }
  };
}

/**
 * gitRepositoryService.ts — .NET WebSocket repository service powering
 * Source Control, Git Changes, and Git History views.
 * Owns AbortScopes + delegates writes/operations to gitRepositoryWrites.ts.
 */
import {
  fetchGitBranchDiff,
  fetchGitBranches,
  fetchGitCheckouts,
  fetchGitDiff,
  fetchGitHistory,
  fetchGitStashes,
  fetchGitStatus,
  isSocketAbort,
  readFileContent,
  type ExpectedSourceDto,
  type GitBranchDiffDto,
  type GitStatusDto
} from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  workbenchTargetKey,
  workbenchTargetSessionField,
  type WorkbenchTarget
} from '@/shared/routing';
import {
  clearSelectedGitFile,
  describeGitError,
  gitPanel,
  resetGitPanelState,
  type GitPanelState,
  type GitSurfaceOwner
} from './gitPanelStore.svelte';
import { createGitRepositoryWrites } from './gitRepositoryWrites';
import {
  clearExpectedSourceCache,
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForProject,
  resolveExpectedSourceForTarget
} from './gitSourceGuard';
import {
  mapGitBranchListDto,
  mapGitCommitDto,
  mapGitFileDiffDto,
  mapGitStashDto,
  mapGitStatusDto,
  type GitBranchCatalog,
  type GitDiffRecord,
  type GitStashItem,
  type GitWorkingFile
} from './gitStatusEntry';
import { gitWorkingCopyStore } from './gitWorkingCopyStore.svelte';

export const COMMIT_HISTORY_LIMIT = 24;

export function absolutePathWithin(root: string, relativePath: string): string {
  const base = root.replace(/\/+$/, '');
  const rel = relativePath.replace(/^\/+/, '');
  return rel === '' ? base : `${base}/${rel}`;
}

function rootOfTarget(target: WorkbenchTarget | null): string | null {
  if (!target) return null;
  return target.kind === 'session' ? (target.checkoutRoot ?? null) : target.folder;
}

export interface GitRepositoryService {
  readonly state: GitPanelState;
  activate(target: WorkbenchTarget | null): void;
  refresh(): Promise<void>;
  refreshStatus(): Promise<void>;
  refreshHistory(): Promise<void>;
  loadMoreHistory(): Promise<void>;
  ensureHistorySurface(): Promise<void>;
  releaseHistorySurface(): void;
  showFileHistory(target: WorkbenchTarget | null, relativePath: string): Promise<void>;
  clearHistoryPath(): Promise<void>;
  selectFile(file: GitWorkingFile, owner?: GitSurfaceOwner): Promise<void>;
  showStoredDiff(target: WorkbenchTarget | null, relativePath: string, owner?: GitSurfaceOwner): Promise<void>;
  clearSelection(owner?: GitSurfaceOwner): void;
  readWorkingDiff(relativePath: string, signal?: AbortSignal): Promise<GitDiffRecord | null>;
  readWorkingFileText(relativePath: string, signal?: AbortSignal): Promise<string | null>;
  readBranchDiff(signal?: AbortSignal): Promise<GitBranchDiffDto | null>;
  stagePaths(paths: string[]): Promise<boolean>;
  stageAll(): Promise<boolean>;
  unstagePaths(paths: string[]): Promise<boolean>;
  unstageAll(): Promise<boolean>;
  commit(message?: string): Promise<boolean>;
  setAmend(on: boolean): void;
  amendCommit(message?: string): Promise<boolean>;
  discardPaths(paths: string[]): Promise<boolean>;
  discardAll(includeUntracked: boolean): Promise<boolean>;
  listBranches(signal?: AbortSignal): Promise<GitBranchCatalog | null>;
  listStashes(signal?: AbortSignal): Promise<GitStashItem[] | null>;
  listWorktrees(signal?: AbortSignal): Promise<{ path: string; branch: string | null }[] | null>;
  createBranch(name: string, checkout?: boolean): Promise<boolean>;
  switchBranch(name: string): Promise<boolean>;
  stashChanges(includeUntracked?: boolean, message?: string): Promise<boolean>;
  popStash(shaOrIndex?: string | number | null): Promise<boolean>;
  runRemoteAction(action: 'fetch' | 'pull' | 'push'): void;
  publishBranch(expectedTargetKey: string, expectedBranch: string, remote: string): void;
  draftCommitMessage(): void;
  cancelOperation(): void;
  addRemote(expectedTargetKey: string, name: string, url: string): Promise<boolean>;
  initRepository(): Promise<boolean>;
  dispose(): void;
}

export function createGitRepositoryService(state: GitPanelState = gitPanel): GitRepositoryService {
  const statusScope = createAbortScope();
  const historyScope = createAbortScope();
  const diffScope = createAbortScope();
  const readScope = createAbortScope();
  let historySurfaces = 0;

  function applyStatusDto(dto: GitStatusDto, target: WorkbenchTarget | null): void {
    const mapped = mapGitStatusDto(dto);
    state.status = mapped;
    state.statusError = '';
    if (mapped.checkoutRoot) state.root = mapped.checkoutRoot;
    if (target) gitWorkingCopyStore.applyStatus(target, dto);
  }

  async function expectedSourceForCurrent(signal?: AbortSignal): Promise<ExpectedSourceDto | null> {
    return await resolveExpectedSourceForTarget(state.target, signal);
  }

  async function refreshSelectedWorkingDiff(relativePath: string): Promise<void> {
    const sessionField = state.sessionField;
    const targetKey = state.targetKey;
    if (!sessionField || !relativePath) return;
    const signal = diffScope.next();
    const revision = ++state.diffRevision;
    state.diffLoading = true;
    state.diffError = '';
    try {
      const expectedSource = await expectedSourceForCurrent(signal);
      if (signal.aborted || state.targetKey !== targetKey || state.diffRevision !== revision) return;
      const fileEntry = state.status?.files.find((f) => f.relativePath === relativePath);
      const dto = await fetchGitDiff(
        {
          session: sessionField,
          path: relativePath,
          originalPath: fileEntry?.originalPath ?? undefined,
          expectedSource
        },
        { signal, key: `git:diff:${targetKey}:${relativePath}` }
      );
      if (signal.aborted || state.targetKey !== targetKey || state.diffRevision !== revision) return;
      state.selectedDiff = mapGitFileDiffDto(dto, fileEntry?.status ?? 'modified');
    } catch (error) {
      invalidateExpectedSourceIfStale(error, state.target?.machine);
      if (
        signal.aborted ||
        state.targetKey !== targetKey ||
        state.diffRevision !== revision ||
        isSocketAbort(error)
      ) {
        return;
      }
      state.selectedDiff = null;
      state.diffError = describeGitError(error, 'Could not read the diff for this file.');
    } finally {
      if (!signal.aborted && state.targetKey === targetKey && state.diffRevision === revision) {
        state.diffLoading = false;
      }
    }
  }

  async function refreshStatus(): Promise<void> {
    const target = state.target;
    const sessionField = state.sessionField;
    const targetKey = state.targetKey;
    if (!target || !sessionField) return;
    const signal = statusScope.next();
    state.statusLoading = true;
    state.statusError = '';
    try {
      const expectedSource = await expectedSourceForCurrent(signal);
      if (signal.aborted || state.targetKey !== targetKey) return;
      const dto = await fetchGitStatus(sessionField, {
        signal,
        key: `git:status:${targetKey}`,
        expectedSource
      });
      if (signal.aborted || state.targetKey !== targetKey) return;
      applyStatusDto(dto, target);
      if (state.selectedPath) {
        const stillPresent = state.status?.files.find((f) => f.relativePath === state.selectedPath);
        if (!stillPresent && state.diffOwner && state.selectedDiff?.relativePath === state.selectedPath) {
          void refreshSelectedWorkingDiff(state.selectedPath);
        }
      }
    } catch (error) {
      invalidateExpectedSourceIfStale(error, target.machine);
      if (signal.aborted || state.targetKey !== targetKey || isSocketAbort(error)) return;
      state.status = null;
      state.statusError = describeGitError(error, 'Could not read git status.');
    } finally {
      if (!signal.aborted && state.targetKey === targetKey) state.statusLoading = false;
    }
  }

  async function refreshHistory(): Promise<void> {
    const sessionField = state.sessionField;
    const targetKey = state.targetKey;
    if (!sessionField) return;
    const signal = historyScope.next();
    state.historyLoading = true;
    state.historyLoadingMore = false;
    state.historyError = '';
    try {
      const expectedSource = await expectedSourceForCurrent(signal);
      if (signal.aborted || state.targetKey !== targetKey) return;
      const page = await fetchGitHistory(
        { session: sessionField, path: state.historyPath || null, expectedSource },
        { signal, key: `git:history:${targetKey}:${state.historyPath}` }
      );
      if (signal.aborted || state.targetKey !== targetKey) return;
      state.history = page.commits.map(mapGitCommitDto);
      state.historyNextCursor = page.nextCursor ?? null;
      state.historyRequested = state.history.length;
      state.historyComplete = !page.nextCursor;
      state.historyPaged = false;
    } catch (error) {
      invalidateExpectedSourceIfStale(error, state.target?.machine);
      if (signal.aborted || state.targetKey !== targetKey || isSocketAbort(error)) return;
      state.history = [];
      state.historyNextCursor = null;
      state.historyComplete = true;
      state.historyError = describeGitError(error, 'Could not read commit history.');
    } finally {
      if (!signal.aborted && state.targetKey === targetKey) state.historyLoading = false;
    }
  }

  async function loadMoreHistory(): Promise<void> {
    const sessionField = state.sessionField;
    const targetKey = state.targetKey;
    const cursor = state.historyNextCursor;
    if (!sessionField || !cursor || state.historyLoading || state.historyLoadingMore) return;
    const signal = historyScope.next();
    state.historyLoadingMore = true;
    state.historyError = '';
    try {
      const expectedSource = await expectedSourceForCurrent(signal);
      if (signal.aborted || state.targetKey !== targetKey) return;
      const page = await fetchGitHistory(
        { session: sessionField, cursor, path: state.historyPath || null, expectedSource },
        { signal, key: `git:history:${targetKey}:${cursor}` }
      );
      if (signal.aborted || state.targetKey !== targetKey) return;
      const seen = new Set(state.history.map((c) => c.sha));
      const appended = page.commits.map(mapGitCommitDto).filter((c) => !seen.has(c.sha));
      state.history = [...state.history, ...appended];
      state.historyNextCursor = page.nextCursor ?? null;
      state.historyRequested = state.history.length;
      state.historyComplete = !page.nextCursor || appended.length === 0;
      state.historyPaged = true;
    } catch (error) {
      invalidateExpectedSourceIfStale(error, state.target?.machine);
      if (signal.aborted || state.targetKey !== targetKey || isSocketAbort(error)) return;
      state.historyError = describeGitError(error, 'Could not load more commits.');
    } finally {
      if (!signal.aborted && state.targetKey === targetKey) state.historyLoadingMore = false;
    }
  }

  async function refresh(): Promise<void> {
    if (!state.sessionField) return;
    if (state.target?.machine && state.target.machine !== 'local') {
      clearExpectedSourceCache(state.target.machine);
    }
    await Promise.all([refreshStatus(), refreshHistory()]);
  }

  async function listStashes(signal?: AbortSignal): Promise<GitStashItem[] | null> {
    const sessionField = state.sessionField;
    if (!sessionField) return null;
    try {
      const expectedSource = await expectedSourceForCurrent(signal);
      const rows = await fetchGitStashes(sessionField, { signal, expectedSource });
      return rows.map((row, idx) => mapGitStashDto(row, idx));
    } catch (error) {
      invalidateExpectedSourceIfStale(error, state.target?.machine);
      throw error;
    }
  }

  const writes = createGitRepositoryWrites({
    state,
    applyStatusDto,
    refresh,
    refreshStatus,
    refreshHistory,
    listStashes
  });

  return {
    state,

    activate(target: WorkbenchTarget | null): void {
      const nextKey = target ? workbenchTargetKey(target) : '';
      const nextSession = target ? workbenchTargetSessionField(target) : '';
      const nextRoot = rootOfTarget(target);
      if (nextKey === state.targetKey && state.activated === Boolean(target)) {
        state.target = target;
        if (nextRoot && !state.root) state.root = nextRoot;
        return;
      }
      statusScope.next();
      historyScope.next();
      diffScope.next();
      readScope.next();
      writes.stopAsyncHandles();
      resetGitPanelState(state, target, nextKey, nextSession, nextRoot);
      state.activated = Boolean(target);
      if (target) {
        const cached = gitWorkingCopyStore.statusFor(target);
        if (cached) applyStatusDto(cached, target);
        void refresh();
      }
    },

    refresh,
    refreshStatus,
    refreshHistory,
    loadMoreHistory,

    async ensureHistorySurface(): Promise<void> {
      historySurfaces += 1;
      if (state.activated && state.history.length === 0 && !state.historyLoading) {
        await refreshHistory();
      }
    },

    releaseHistorySurface(): void {
      historySurfaces = Math.max(0, historySurfaces - 1);
      if (historySurfaces === 0 && state.historyPath !== '') state.historyPath = '';
    },

    async showFileHistory(target: WorkbenchTarget | null, relativePath: string): Promise<void> {
      if (target) this.activate(target);
      state.historyPath = relativePath;
      await refreshHistory();
    },

    async clearHistoryPath(): Promise<void> {
      if (state.historyPath === '') return;
      state.historyPath = '';
      await refreshHistory();
    },

    async selectFile(file: GitWorkingFile, owner: GitSurfaceOwner = 'compact'): Promise<void> {
      state.selectedPath = file.relativePath;
      state.selectedPaths[owner] = file.relativePath;
      state.diffOwner = owner;
      state.selectedDiff = null;
      await refreshSelectedWorkingDiff(file.relativePath);
    },

    async showStoredDiff(
      target: WorkbenchTarget | null,
      relativePath: string,
      owner: GitSurfaceOwner = 'large'
    ): Promise<void> {
      if (target) this.activate(target);
      state.selectedPath = relativePath;
      state.selectedPaths[owner] = relativePath;
      state.diffOwner = owner;
      await refreshSelectedWorkingDiff(relativePath);
    },

    clearSelection(owner?: GitSurfaceOwner): void {
      diffScope.next();
      clearSelectedGitFile(state, owner ?? null);
    },

    async readWorkingDiff(relativePath: string, signal?: AbortSignal): Promise<GitDiffRecord | null> {
      const sessionField = state.sessionField;
      if (!sessionField || !relativePath) return null;
      try {
        const expectedSource = await expectedSourceForCurrent(signal);
        const fileEntry = state.status?.files.find((f) => f.relativePath === relativePath);
        const dto = await fetchGitDiff(
          {
            session: sessionField,
            path: relativePath,
            originalPath: fileEntry?.originalPath ?? undefined,
            expectedSource
          },
          { signal }
        );
        return mapGitFileDiffDto(dto, fileEntry?.status ?? 'modified');
      } catch (error) {
        invalidateExpectedSourceIfStale(error, state.target?.machine);
        throw error;
      }
    },

    async readWorkingFileText(relativePath: string, signal?: AbortSignal): Promise<string | null> {
      const sessionField = state.sessionField;
      if (!sessionField || !relativePath) return null;
      const chunk = await readFileContent({ session: sessionField, path: relativePath }, { signal });
      return chunk.binary ? null : chunk.content;
    },

    async readBranchDiff(signal?: AbortSignal): Promise<GitBranchDiffDto | null> {
      const sessionField = state.sessionField;
      if (!sessionField) return null;
      try {
        const expectedSource = await expectedSourceForCurrent(signal);
        return await fetchGitBranchDiff(sessionField, {
          signal,
          key: `git:branchDiff:${state.targetKey}`,
          expectedSource
        });
      } catch (error) {
        invalidateExpectedSourceIfStale(error, state.target?.machine);
        throw error;
      }
    },

    async listBranches(signal?: AbortSignal): Promise<GitBranchCatalog | null> {
      const sessionField = state.sessionField;
      if (!sessionField) return null;
      try {
        const effectiveSignal = signal ?? readScope.next();
        const expectedSource = await expectedSourceForCurrent(effectiveSignal);
        const dto = await fetchGitBranches(sessionField, {
          signal: effectiveSignal,
          key: `git:branches:${state.targetKey}`,
          expectedSource
        });
        return mapGitBranchListDto(dto);
      } catch (error) {
        invalidateExpectedSourceIfStale(error, state.target?.machine);
        throw error;
      }
    },

    listStashes,

    async listWorktrees(signal?: AbortSignal): Promise<{ path: string; branch: string | null }[] | null> {
      const sessionField = state.sessionField;
      const target = state.target;
      if (!sessionField || !target || target.kind !== 'session') return null;
      try {
        const expectedSource = await resolveExpectedSourceForProject(target.machine, signal);
        const res = await fetchGitCheckouts(sessionField, { signal, expectedSource });
        return (res.worktrees ?? []).map((wt) => ({ path: wt.path, branch: wt.branch ?? null }));
      } catch (error) {
        invalidateExpectedSourceIfStale(error, target.machine);
        throw error;
      }
    },

    stagePaths: writes.stagePaths,
    stageAll: writes.stageAll,
    unstagePaths: writes.unstagePaths,
    unstageAll: writes.unstageAll,
    commit: writes.commit,
    setAmend: writes.setAmend,
    amendCommit: writes.amendCommit,
    discardPaths: writes.discardPaths,
    discardAll: writes.discardAll,
    createBranch: writes.createBranch,
    switchBranch: writes.switchBranch,
    stashChanges: writes.stashChanges,
    popStash: writes.popStash,
    runRemoteAction: writes.runRemoteAction,
    publishBranch: writes.publishBranch,
    draftCommitMessage: writes.draftCommitMessage,
    cancelOperation: writes.cancelOperation,
    addRemote: writes.addRemote,
    initRepository: writes.initRepository,

    dispose(): void {
      statusScope.dispose();
      historyScope.dispose();
      diffScope.dispose();
      readScope.dispose();
      writes.stopAsyncHandles();
    }
  };
}

export const gitRepositoryService = createGitRepositoryService();

/**
 * gitCommitFilesService.ts — .NET WebSocket calls for inspecting a commit's files and per-file diffs.
 * Owns an AbortScope so a superseded read or release() aborts cleanly and never overwrites newer state.
 */
import {
  fetchGitCommitDiff,
  fetchGitCommitFiles,
  isSocketAbort,
  type ExpectedSourceDto
} from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  workbenchTargetKey,
  workbenchTargetSessionField,
  type WorkbenchTarget
} from '@/shared/routing';
import {
  COMMIT_FILES_DESKTOP_ONLY_MESSAGE,
  UNREADABLE_PATH_MESSAGE,
  commitFilesEntry,
  gitCommitFiles,
  gitCommitFilesView,
  isCommitExpanded,
  isUnreadableGitPath,
  resetGitCommitFilesState,
  type GitCommitFilesState
} from './gitCommitFilesStore.svelte';
import { describeGitError, gitPanel, type GitSurfaceOwner } from './gitPanelStore.svelte';
import { resolveExpectedSourceForTarget } from './gitSourceGuard';
import {
  mapGitCommitFileDto,
  mapGitFileDiffDto,
  type GitCommitFileEntry,
  type GitDiffRecord
} from './gitStatusEntry';

export interface CommitDiffTarget {
  root: string | null;
  selectedPath: string;
  selectedPaths: Record<GitSurfaceOwner, string>;
  diffOwner: GitSurfaceOwner | null;
  diffRevision: number;
  selectedDiff: GitDiffRecord | null;
  diffLoading: boolean;
  diffError: string;
}

export interface GitCommitFilesServiceOptions {
  state?: GitCommitFilesState;
  panel?: CommitDiffTarget;
  owner?: GitSurfaceOwner;
  readFiles?(
    sessionField: string,
    sha: string,
    signal: AbortSignal,
    expectedSource?: ExpectedSourceDto | null
  ): Promise<GitCommitFileEntry[] | null>;
  readDiff?(
    sessionField: string,
    sha: string,
    relativePath: string,
    signal: AbortSignal,
    expectedSource?: ExpectedSourceDto | null
  ): Promise<GitDiffRecord | null>;
  clearPanelSelection?(): void;
}

export interface GitCommitFilesService {
  readonly state: GitCommitFilesState;
  activate(target: WorkbenchTarget | null): void;
  release(): void;
  toggleCommit(sha: string, isMerge: boolean): Promise<void>;
  loadCommitFiles(sha: string, isMerge: boolean): Promise<void>;
  selectCommitFile(sha: string, file: GitCommitFileEntry): Promise<void>;
  clearSelection(): void;
  restoreSelection(): Promise<void>;
}

async function defaultReadFiles(
  sessionField: string,
  sha: string,
  signal: AbortSignal,
  expectedSource?: ExpectedSourceDto | null
): Promise<GitCommitFileEntry[]> {
  const rows = await fetchGitCommitFiles(
    { session: sessionField, sha, expectedSource },
    { signal, key: `git:commitFiles:${sessionField}:${sha}` }
  );
  return rows.map(mapGitCommitFileDto);
}

async function defaultReadDiff(
  sessionField: string,
  sha: string,
  relativePath: string,
  signal: AbortSignal,
  expectedSource?: ExpectedSourceDto | null
): Promise<GitDiffRecord> {
  const dto = await fetchGitCommitDiff(
    { session: sessionField, sha, path: relativePath, expectedSource },
    { signal, key: `git:commitDiff:${sessionField}:${sha}:${relativePath}` }
  );
  return mapGitFileDiffDto(dto);
}

function rootOfTarget(target: WorkbenchTarget | null): string | null {
  if (!target) return null;
  return target.kind === 'session' ? (target.checkoutRoot ?? null) : target.folder;
}

export function createGitCommitFilesService(
  options: GitCommitFilesServiceOptions = {}
): GitCommitFilesService {
  const state = options.state ?? gitCommitFiles;
  const panel = options.panel ?? gitPanel;
  const owner = options.owner ?? 'compact';
  const view = () => gitCommitFilesView(state, owner);
  const readFiles = options.readFiles ?? defaultReadFiles;
  const readDiff = options.readDiff ?? defaultReadDiff;
  const clearPanelSelection =
    options.clearPanelSelection ??
    (() => {
      panel.selectedPaths[owner] = '';
      if (panel.diffOwner === owner) {
        panel.diffRevision += 1;
        panel.selectedPath = '';
        panel.diffOwner = null;
        panel.selectedDiff = null;
        panel.diffLoading = false;
        panel.diffError = '';
      }
    });

  let activeTarget: WorkbenchTarget | null = null;
  const filesScope = createAbortScope();
  const diffScope = createAbortScope();

  async function loadCommitFiles(sha: string): Promise<void> {
    const sessionField = state.sessionField;
    if (!sessionField || sha.trim() === '') return;

    const revision = state.revision;
    const targetKey = state.targetKey;
    state.byCommit[sha] = { ...commitFilesEntry(state, sha), loading: true, error: '' };
    const entry = state.byCommit[sha];
    const signal = filesScope.next();

    const stillCurrent = () =>
      !signal.aborted &&
      state.byCommit[sha] === entry &&
      state.targetKey === targetKey &&
      state.revision === revision &&
      (isCommitExpanded(state, sha, 'compact') || isCommitExpanded(state, sha, 'large'));

    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget, signal);
      if (!stillCurrent()) return;
      const files = await readFiles(sessionField, sha, signal, expectedSource);
      if (!stillCurrent()) return;
      if (!files) {
        Object.assign(entry, {
          files: [],
          loaded: false,
          error: COMMIT_FILES_DESKTOP_ONLY_MESSAGE
        });
        return;
      }
      Object.assign(entry, { files, loaded: true, error: '' });
    } catch (error) {
      if (!stillCurrent() || isSocketAbort(error)) return;
      Object.assign(entry, {
        files: [],
        loaded: false,
        error: describeGitError(error, 'Could not read what this commit changed.')
      });
    } finally {
      if (stillCurrent()) entry.loading = false;
    }
  }

  async function selectCommitFile(sha: string, file: GitCommitFileEntry): Promise<void> {
    const sessionField = state.sessionField;
    if (!sessionField) return;
    const revision = state.revision;
    const targetKey = state.targetKey;

    clearPanelSelection();
    view().selectedCommitSha = sha;
    view().selectedRelativePath = file.relativePath;
    panel.selectedPath = file.relativePath;
    panel.selectedPaths[owner] = file.relativePath;
    panel.diffOwner = owner;
    panel.diffRevision += 1;
    panel.selectedDiff = null;
    panel.diffError = '';

    if (isUnreadableGitPath(file.relativePath)) {
      diffScope.next();
      panel.diffLoading = false;
      panel.diffError = UNREADABLE_PATH_MESSAGE;
      return;
    }

    const signal = diffScope.next();
    panel.diffLoading = true;
    const panelRevision = panel.diffRevision;
    const stillCurrent = () =>
      !signal.aborted &&
      state.targetKey === targetKey &&
      state.revision === revision &&
      panel.diffRevision === panelRevision;

    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget, signal);
      if (!stillCurrent()) return;
      const diff = await readDiff(sessionField, sha, file.relativePath, signal, expectedSource);
      if (!stillCurrent()) return;
      if (!diff) {
        panel.diffError = COMMIT_FILES_DESKTOP_ONLY_MESSAGE;
        return;
      }
      panel.selectedDiff = diff;
    } catch (error) {
      if (!stillCurrent() || isSocketAbort(error)) return;
      panel.diffError = describeGitError(error, 'Could not read the changes for this file.');
    } finally {
      if (stillCurrent()) panel.diffLoading = false;
    }
  }

  function clearSelection(): void {
    diffScope.next();
    view().selectedCommitSha = '';
    view().selectedRelativePath = '';
    clearPanelSelection();
  }

  async function restoreSelection(): Promise<void> {
    const selected = view();
    if (!selected.selectedCommitSha || !selected.selectedRelativePath) return;
    await selectCommitFile(selected.selectedCommitSha, {
      relativePath: selected.selectedRelativePath,
      status: 'modified',
      badge: 'M'
    });
  }

  return {
    state,

    activate(target: WorkbenchTarget | null): void {
      const nextKey = target ? workbenchTargetKey(target) : '';
      activeTarget = target;
      if (nextKey === state.targetKey) return;
      filesScope.next();
      diffScope.next();
      if (view().selectedCommitSha !== '' || panel.diffLoading) clearPanelSelection();
      resetGitCommitFilesState(
        state,
        nextKey,
        target ? workbenchTargetSessionField(target) : '',
        rootOfTarget(target)
      );
    },

    release(): void {
      activeTarget = null;
      filesScope.next();
      diffScope.next();
      const own = view();
      const otherOwner: GitSurfaceOwner = owner === 'compact' ? 'large' : 'compact';
      const other = gitCommitFilesView(state, otherOwner);
      const hadSelection = own.selectedCommitSha !== '' || (panel.diffOwner === owner && panel.diffLoading);
      own.expanded = {};
      own.selectedCommitSha = '';
      own.selectedRelativePath = '';
      if (hadSelection) clearPanelSelection();
      for (const sha of Object.keys(state.byCommit)) {
        if (!other.expanded[sha]) delete state.byCommit[sha];
      }
      const otherIdle =
        Object.keys(other.expanded).length === 0 &&
        other.selectedCommitSha === '' &&
        other.selectedRelativePath === '';
      if (otherIdle) {
        resetGitCommitFilesState(state, '', '', null);
      }
    },

    async toggleCommit(sha: string, isMerge: boolean): Promise<void> {
      if (isCommitExpanded(state, sha, owner)) {
        delete view().expanded[sha];
        const other: GitSurfaceOwner = owner === 'compact' ? 'large' : 'compact';
        if (!isCommitExpanded(state, sha, other)) {
          delete state.byCommit[sha];
        }
        if (view().selectedCommitSha === sha) clearSelection();
        return;
      }
      view().expanded[sha] = true;
      const entry = commitFilesEntry(state, sha);
      if (entry.loaded || entry.loading) return;
      await loadCommitFiles(sha);
      void isMerge;
    },

    async loadCommitFiles(sha: string, isMerge: boolean): Promise<void> {
      void isMerge;
      await loadCommitFiles(sha);
    },

    selectCommitFile,
    clearSelection,
    restoreSelection
  };
}

export const gitCommitFilesService = createGitCommitFilesService();

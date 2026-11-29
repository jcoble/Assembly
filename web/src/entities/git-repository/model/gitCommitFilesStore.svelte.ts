import type { GitCommitFileEntry } from './gitStatusEntry';
import type { GitSurfaceOwner } from './gitPanelStore.svelte';

export const COMMIT_FILES_DESKTOP_ONLY_MESSAGE =
  'Reading a commit runs in the desktop app. Nothing here can answer that.';

export const MERGE_HAS_NO_CHANGES_MESSAGE =
  'This is a merge, and a merge brings no changes of its own. Open the commits it brought in to see the work.';

export const UNREADABLE_PATH_MESSAGE =
  'This file has a name git could not print in plain letters, so its changes cannot be shown here yet.';

export interface GitCommitFilesEntry {
  files: GitCommitFileEntry[];
  loading: boolean;
  loaded: boolean;
  error: string;
}

export interface GitCommitFilesViewState {
  expanded: Record<string, boolean>;
  selectedCommitSha: string;
  selectedRelativePath: string;
}

export interface GitCommitFilesState {
  revision: number;
  targetKey: string;
  sessionField: string;
  root: string | null;
  byCommit: Record<string, GitCommitFilesEntry>;
  views: Record<GitSurfaceOwner, GitCommitFilesViewState>;
}

function createGitCommitFilesViewState(): GitCommitFilesViewState {
  return { expanded: {}, selectedCommitSha: '', selectedRelativePath: '' };
}

export function createGitCommitFilesEntry(): GitCommitFilesEntry {
  return { files: [], loading: false, loaded: false, error: '' };
}

export function createGitCommitFilesState(): GitCommitFilesState {
  return {
    revision: 0,
    targetKey: '',
    sessionField: '',
    root: null,
    byCommit: {},
    views: {
      compact: createGitCommitFilesViewState(),
      large: createGitCommitFilesViewState()
    }
  };
}

export function resetGitCommitFilesState(
  state: GitCommitFilesState,
  targetKey: string,
  sessionField: string,
  root: string | null
): void {
  state.revision = (state.revision ?? 0) + 1;
  state.targetKey = targetKey;
  state.sessionField = sessionField;
  state.root = root;
  state.byCommit = {};
  state.views = {
    compact: createGitCommitFilesViewState(),
    large: createGitCommitFilesViewState()
  };
}

export function gitCommitFilesView(
  state: GitCommitFilesState,
  owner: GitSurfaceOwner = 'compact'
): GitCommitFilesViewState {
  return state.views[owner];
}

export function isCommitExpanded(
  state: GitCommitFilesState,
  sha: string,
  owner: GitSurfaceOwner = 'compact'
): boolean {
  return gitCommitFilesView(state, owner).expanded[sha] === true;
}

export function resetGitCommitFilesView(
  state: GitCommitFilesState,
  owner: GitSurfaceOwner
): void {
  const opened = Object.keys(state.views[owner].expanded);
  state.views[owner] = createGitCommitFilesViewState();
  const other: GitSurfaceOwner = owner === 'compact' ? 'large' : 'compact';
  for (const sha of opened) {
    if (!state.views[other].expanded[sha]) delete state.byCommit[sha];
  }
}

export function commitFilesEntry(
  state: GitCommitFilesState,
  sha: string
): GitCommitFilesEntry {
  return state.byCommit[sha] ?? createGitCommitFilesEntry();
}

export function summarizeCommitFiles(files: readonly GitCommitFileEntry[]): string {
  if (files.length === 0) return 'No files';
  return files.length === 1 ? '1 file' : `${files.length} files`;
}

export function describeCommitFiles(entry: GitCommitFilesEntry, isMerge: boolean): string {
  if (entry.error !== '') return entry.error;
  if (entry.loading) return 'Reading what this commit changed…';
  if (entry.files.length > 0) return '';
  if (!entry.loaded) return 'Nothing read yet.';
  return isMerge ? MERGE_HAS_NO_CHANGES_MESSAGE : 'This commit changed no files.';
}

export function isUnreadableGitPath(relativePath: string): boolean {
  const value = relativePath ?? '';
  if (value.startsWith('"') || value.endsWith('"')) return true;
  return /\\[0-3][0-7]{2}/.test(value);
}

export function splitRepositoryPath(relativePath: string): { name: string; folder: string } {
  const value = relativePath ?? '';
  const isFolder = value.endsWith('/');
  const trimmed = isFolder ? value.slice(0, -1) : value;
  const index = trimmed.lastIndexOf('/');
  const name = index < 0 ? trimmed : trimmed.slice(index + 1);
  return {
    name: isFolder ? `${name}/` : name,
    folder: index < 0 ? '' : trimmed.slice(0, index)
  };
}

export const gitCommitFiles = $state<GitCommitFilesState>(createGitCommitFilesState());

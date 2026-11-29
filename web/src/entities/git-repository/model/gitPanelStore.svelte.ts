/**
 * Reactive runes state for Source Control, Git Changes, and Git History views.
 * Pure state container + pure view-model helpers; all IO lives in gitRepositoryService.ts.
 */
import type { WorkbenchTarget } from '@/shared/routing';
import type {
  GitCommitEntry,
  GitDiffRecord,
  GitWorkingFile,
  GitWorkingStatus
} from './gitStatusEntry';

export type GitActionKind =
  | 'stage'
  | 'unstage'
  | 'commit'
  | 'amend'
  | 'discard'
  | 'branch'
  | 'stash'
  | 'fetch'
  | 'pull'
  | 'push'
  | 'publish'
  | 'draft'
  | 'init';

export type GitSurfaceOwner = 'compact' | 'large';

export interface GitPanelState {
  target: WorkbenchTarget | null;
  targetKey: string;
  sessionField: string;
  root: string | null;
  activated: boolean;
  desktopOnly: boolean;

  status: GitWorkingStatus | null;
  statusLoading: boolean;
  statusError: string;

  history: GitCommitEntry[];
  historyPath: string;
  historyLoading: boolean;
  historyError: string;
  historyRequested: number;
  historyNextCursor: string | null;
  historyLoadingMore: boolean;
  historyComplete: boolean;
  historyPaged: boolean;

  selectedPath: string;
  selectedPaths: Record<GitSurfaceOwner, string>;
  diffOwner: GitSurfaceOwner | null;
  diffRevision: number;
  selectedDiff: GitDiffRecord | null;
  diffLoading: boolean;
  diffError: string;

  commitMessage: string;
  amend: boolean;
  actionBusy: GitActionKind | '';
  actionStatus: string;
  actionError: string;
}

export function createGitPanelState(): GitPanelState {
  return {
    target: null,
    targetKey: '',
    sessionField: '',
    root: null,
    activated: false,
    desktopOnly: false,
    status: null,
    statusLoading: false,
    statusError: '',
    history: [],
    historyPath: '',
    historyLoading: false,
    historyError: '',
    historyRequested: 0,
    historyNextCursor: null,
    historyLoadingMore: false,
    historyComplete: false,
    historyPaged: false,
    selectedPath: '',
    selectedPaths: { compact: '', large: '' },
    diffOwner: null,
    diffRevision: 0,
    selectedDiff: null,
    diffLoading: false,
    diffError: '',
    commitMessage: '',
    amend: false,
    actionBusy: '',
    actionStatus: '',
    actionError: ''
  };
}

export function resetGitPanelState(
  state: GitPanelState,
  target: WorkbenchTarget | null,
  targetKey = '',
  sessionField = '',
  root: string | null = null
): void {
  const fresh = createGitPanelState();
  Object.assign(state, fresh, { target, targetKey, sessionField, root });
}

export function clearSelectedGitFile(
  state: GitPanelState,
  owner: GitSurfaceOwner | null = null
): void {
  if (owner) state.selectedPaths[owner] = '';
  else state.selectedPaths = { compact: '', large: '' };
  if (owner && state.diffOwner !== owner) return;
  state.diffRevision += 1;
  state.selectedPath = '';
  state.diffOwner = null;
  state.selectedDiff = null;
  state.diffLoading = false;
  state.diffError = '';
}

export const gitPanel = $state<GitPanelState>(createGitPanelState());

export type GitStatusGroupId = 'staged' | 'unstaged' | 'untracked';

export interface GitStatusFileGroup {
  id: GitStatusGroupId;
  label: string;
  files: GitWorkingFile[];
  action: 'stage' | 'unstage';
}

export function isGitFileStaged(file: GitWorkingFile | null | undefined): boolean {
  return Boolean(file?.indexStatus && file.badge !== '?');
}

export function isGitFileUntracked(file: GitWorkingFile): boolean {
  return file.badge === '?' || file.indexStatus === '?' || file.worktreeStatus === '?';
}

export function hasGitFileUnstagedChanges(file: GitWorkingFile): boolean {
  return isGitFileUntracked(file) || Boolean(file.worktreeStatus);
}

export function isGitFileDeleted(file: GitWorkingFile): boolean {
  return file.badge === 'D' || file.worktreeStatus === 'deleted';
}

export function buildGitStatusFileGroups(files: GitWorkingFile[]): GitStatusFileGroup[] {
  const staged = files.filter(isGitFileStaged);
  const unstaged = files.filter(
    (file) => hasGitFileUnstagedChanges(file) && !isGitFileUntracked(file)
  );
  const untracked = files.filter(isGitFileUntracked);

  const groups: GitStatusFileGroup[] = [
    { id: 'staged', label: 'Staged', files: staged, action: 'unstage' },
    { id: 'unstaged', label: 'Changed', files: unstaged, action: 'stage' },
    { id: 'untracked', label: 'New files', files: untracked, action: 'stage' }
  ];
  return groups.filter((group) => group.files.length > 0);
}

export function describeGitStatusGroups(groups: GitStatusFileGroup[]): string {
  if (groups.length === 0) return 'No changed files';
  return groups.map((group) => `${group.label} ${group.files.length}`).join(' · ');
}

export function gitStatusGroupActionLabel(group: GitStatusFileGroup): string {
  return group.action === 'unstage' ? 'Unstage all' : 'Stage all';
}

export function gitFileTitle(file: GitWorkingFile): string {
  const states = [
    file.indexStatus ? `Staged: ${file.indexStatus}` : '',
    file.worktreeStatus ? `On disk: ${file.worktreeStatus}` : ''
  ].filter(Boolean);
  return states.length > 0 ? `${file.relativePath}\n${states.join('\n')}` : file.relativePath;
}

export function describeGitFileChange(file: GitWorkingFile): string {
  if (file.indexStatus && file.worktreeStatus) {
    return `${file.indexStatus} + ${file.worktreeStatus}`;
  }
  return file.status || 'changed';
}

export function canLoadMoreGitHistory(state: GitPanelState): boolean {
  return (
    state.activated &&
    !state.desktopOnly &&
    state.history.length > 0 &&
    !state.historyComplete &&
    state.historyNextCursor !== null &&
    !state.historyLoading &&
    !state.historyLoadingMore
  );
}

export function describeGitHistoryCount(state: GitPanelState): string {
  const shown = state.history.length;
  if (shown === 0) return '';
  if (state.historyComplete) return String(shown);
  return `${shown} so far`;
}

export function describeGitHistoryFooter(state: GitPanelState): string {
  const shown = state.history.length;
  if (shown === 0) return '';
  if (!state.historyComplete) return `Showing ${shown} so far.`;
  if (!state.historyPaged) return `Showing all ${shown} commits.`;
  return `Showing all ${shown} commits loaded across pages.`;
}

export function describeGitBranch(status: GitWorkingStatus | null): string {
  if (!status) return 'No repository loaded';
  const parts: string[] = [status.branch ?? 'no branch checked out'];
  if (!status.hasUpstream) {
    parts.push('no upstream branch');
  } else {
    if (status.ahead > 0) parts.push(`${status.ahead} to push`);
    if (status.behind > 0) parts.push(`${status.behind} to pull`);
    if (status.ahead === 0 && status.behind === 0) parts.push('up to date');
  }
  return parts.join(' · ');
}

export function describeGitBranchTitle(status: GitWorkingStatus | null): string {
  if (!status) return 'No repository loaded';
  const branch = status.branch ?? '';
  const lines: string[] = [branch === '' ? 'No branch is checked out.' : `Branch: ${branch}`];
  if (!status.hasUpstream) {
    lines.push('This branch has no matching branch on the remote yet.');
  } else if (status.ahead === 0 && status.behind === 0) {
    lines.push('Up to date with the remote.');
  } else {
    if (status.ahead > 0) {
      lines.push(
        `${status.ahead} commit${status.ahead === 1 ? '' : 's'} here that the remote does not have.`
      );
    }
    if (status.behind > 0) {
      lines.push(
        `${status.behind} commit${status.behind === 1 ? '' : 's'} on the remote that you do not have.`
      );
    }
  }
  return lines.join('\n');
}

export function repositoryLabel(root: string | null): string {
  if (!root) return '';
  const trimmed = root.replace(/\/+$/, '');
  const index = trimmed.lastIndexOf('/');
  return index >= 0 ? trimmed.slice(index + 1) : trimmed;
}

export function hasStagedChanges(status: GitWorkingStatus | null): boolean {
  return (status?.files ?? []).some(isGitFileStaged);
}

export function isNotARepositoryError(message: string): boolean {
  return /not a git repository|must be run in a work tree|isn't a git repository/i.test(message);
}

export function isPlainFolderError(message: string): boolean {
  return /not a git repository|isn't a git repository/i.test(message);
}

export function describeGitError(error: unknown, fallback: string): string {
  const message = error instanceof Error ? error.message : String(error ?? '');
  return message.trim() === '' ? fallback : message.trim();
}

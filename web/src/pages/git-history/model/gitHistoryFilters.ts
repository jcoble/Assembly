import { buildGitStatusFileGroups, type GitWorkingStatus } from '@/entities/git-repository';
import type { GitGraphCommitRow } from './gitGraphViewModel';

export interface GitHistoryFilter {
  branch: string;
  author: string;
  search: string;
}

export const EMPTY_GIT_HISTORY_FILTER: GitHistoryFilter = {
  branch: '',
  author: '',
  search: ''
};

export interface GitHistoryRepositoryOption {
  path: string;
  label: string;
  branch: string;
}

export interface GitHistoryUncommittedRow {
  changedCount: number;
  countLabel: string;
  detail: string;
}

export function isGitHistoryFilterActive(filter: GitHistoryFilter): boolean {
  return (
    filter.branch.trim() !== '' || filter.author.trim() !== '' || filter.search.trim() !== ''
  );
}

export function gitHistoryAuthors(rows: readonly GitGraphCommitRow[]): string[] {
  const authors = new Set<string>();
  for (const row of rows) {
    const author = row.author.trim();
    if (author !== '') authors.add(author);
  }
  return [...authors].sort((left, right) => left.localeCompare(right));
}

export function gitHistoryBranches(rows: readonly GitGraphCommitRow[]): string[] {
  const branches = new Set<string>();
  for (const row of rows) {
    for (const label of row.refs.branchLabels) branches.add(label);
    for (const label of row.refs.remoteLabels) branches.add(label);
  }
  return [...branches].sort((left, right) => left.localeCompare(right));
}

export function gitHistoryBranchScope(
  rows: readonly GitGraphCommitRow[],
  branch: string
): Set<string> | null {
  const wanted = branch.trim();
  if (wanted === '') return null;

  const bySha = new Map(rows.map((row) => [row.sha, row]));
  const queue = rows
    .filter(
      (row) => row.refs.branchLabels.includes(wanted) || row.refs.remoteLabels.includes(wanted)
    )
    .map((row) => row.sha);

  const reached = new Set<string>(queue);
  while (queue.length > 0) {
    const sha = queue.pop()!;
    for (const parent of bySha.get(sha)?.parentHint.parentShas ?? []) {
      if (reached.has(parent) || !bySha.has(parent)) continue;
      reached.add(parent);
      queue.push(parent);
    }
  }
  return reached;
}

export function filterGitHistoryRows(
  rows: readonly GitGraphCommitRow[],
  filter: GitHistoryFilter
): GitGraphCommitRow[] {
  const scope = gitHistoryBranchScope(rows, filter.branch);
  const author = filter.author.trim();
  const search = filter.search.trim().toLowerCase();

  return rows.filter((row) => {
    if (scope && !scope.has(row.sha)) return false;
    if (author !== '' && row.author.trim() !== author) return false;
    if (search !== '' && !row.searchText.toLowerCase().includes(search)) return false;
    return true;
  });
}

export function gitHistoryUncommittedRow(
  status: GitWorkingStatus | null,
  filter: GitHistoryFilter
): GitHistoryUncommittedRow | null {
  if (!status) return null;
  if (filter.author.trim() !== '' || filter.search.trim() !== '') return null;

  const files = status.files ?? [];
  if (files.length === 0) return null;

  const groups = buildGitStatusFileGroups(files);
  return {
    changedCount: files.length,
    countLabel: `${files.length} ${files.length === 1 ? 'file' : 'files'}`,
    detail: groups.map((group) => `${group.label} ${group.files.length}`).join(' · ')
  };
}

export function gitHistoryRepositoryOptions(
  currentRoot: string | null,
  worktrees: readonly { path: string; branch?: string | null }[]
): GitHistoryRepositoryOption[] {
  const options: GitHistoryRepositoryOption[] = [];
  const seen = new Set<string>();

  const add = (path: string, branch: string): void => {
    const trimmed = path.replace(/\/+$/, '').trim();
    if (trimmed === '' || seen.has(trimmed)) return;
    seen.add(trimmed);
    options.push({ path: trimmed, label: lastSegment(trimmed), branch: branch.trim() });
  };

  const branchByPath = new Map<string, string>();
  for (const worktree of worktrees) {
    const path = (worktree.path ?? '').replace(/\/+$/, '').trim();
    if (path !== '' && !branchByPath.has(path)) branchByPath.set(path, worktree.branch ?? '');
  }

  if (currentRoot) {
    const trimmed = currentRoot.replace(/\/+$/, '').trim();
    add(trimmed, branchByPath.get(trimmed) ?? '');
  }
  for (const worktree of worktrees) add(worktree.path ?? '', worktree.branch ?? '');
  return options;
}

function lastSegment(path: string): string {
  const index = path.lastIndexOf('/');
  return index >= 0 ? path.slice(index + 1) : path;
}

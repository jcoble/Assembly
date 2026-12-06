import type { GitBranchItem } from '@/entities/git-repository';

const REFUSED_CHARACTERS = ['~', '^', ':', '?', '*', '[', '\\'];

export const BRANCH_NAME_LIMIT = 200;

export interface SourceControlWorktreeItem {
  path: string;
  folderName: string;
  branch: string | null;
  isMain: boolean;
  isDirty: boolean;
}

export interface PendingBranchConflict {
  kind: 'switch' | 'create';
  branch: string;
}

export function normalizeGitPath(path: string | null | undefined): string {
  const trimmed = (path ?? '').trim();
  if (!trimmed) return '';
  const withoutTrailing = trimmed.replace(/\/+$/, '');
  return withoutTrailing || (trimmed.startsWith('/') ? '/' : '');
}

export function worktreeDisplayName(
  path: string | null | undefined,
  isMain = false
): string {
  if (isMain) return 'main checkout';
  const clean = normalizeGitPath(path);
  if (!clean) return 'checkout';
  return clean.split('/').filter(Boolean).at(-1) ?? clean;
}

export function filterWorktrees(
  worktrees: readonly SourceControlWorktreeItem[],
  query: string
): SourceControlWorktreeItem[] {
  const wanted = query.trim().toLowerCase();
  if (wanted === '') return [...worktrees];
  return worktrees.filter((wt) => {
    const label = worktreeDisplayName(wt.path, wt.isMain).toLowerCase();
    return (
      label.includes(wanted) ||
      wt.folderName.toLowerCase().includes(wanted) ||
      (wt.branch ?? '').toLowerCase().includes(wanted) ||
      wt.path.toLowerCase().includes(wanted)
    );
  });
}

export function filterBranches(branches: GitBranchItem[], query: string): GitBranchItem[] {
  const wanted = query.trim().toLowerCase();
  if (wanted === '') return branches;
  return branches.filter(
    (branch) =>
      branch.name.toLowerCase().includes(wanted) ||
      branch.subject.toLowerCase().includes(wanted)
  );
}

export function describeBranchRow(branch: GitBranchItem): string {
  const parts = [branch.upstream ? `tracks ${branch.upstream}` : 'no remote branch'];
  if (branch.subject) parts.push(branch.subject);
  return parts.join(' · ');
}

export function branchWorktreeRoot(branch: GitBranchItem): string | null {
  return branch.isCurrent || !branch.worktreePath ? null : branch.worktreePath;
}

export function worktreePillForBranch(
  branch: GitBranchItem,
  worktrees: readonly SourceControlWorktreeItem[],
  activeRoot: string | null | undefined
): { path: string; label: string } | null {
  if (branch.isCurrent) return null;
  const active = normalizeGitPath(activeRoot);
  const direct = normalizeGitPath(branchWorktreeRoot(branch));
  if (direct && direct !== active) {
    const matched = worktrees.find((wt) => normalizeGitPath(wt.path) === direct);
    return { path: direct, label: worktreeDisplayName(direct, Boolean(matched?.isMain)) };
  }
  const byBranch = worktrees.find(
    (wt) => wt.branch === branch.name && normalizeGitPath(wt.path) !== active
  );
  if (!byBranch) return null;
  return {
    path: normalizeGitPath(byBranch.path),
    label: worktreeDisplayName(byBranch.path, byBranch.isMain)
  };
}

export function branchNameProblem(name: string, existing: string[] = []): string {
  const trimmed = name.trim();
  if (trimmed === '') return '';
  if (trimmed.startsWith('-')) return 'A branch name cannot start with a dash.';
  if (trimmed.length > BRANCH_NAME_LIMIT) return 'That branch name is too long.';
  if (/\s/.test(trimmed)) return 'Branch names cannot contain spaces.';
  const refused = REFUSED_CHARACTERS.find((character) => trimmed.includes(character));
  if (refused) return `Branch names cannot contain ${refused}`;
  if (trimmed.includes('..')) return 'Branch names cannot contain two dots in a row.';
  if (trimmed.startsWith('/') || trimmed.endsWith('/')) {
    return 'Branch names cannot start or end with a slash.';
  }
  if (trimmed.endsWith('.lock')) return 'Branch names cannot end with .lock';
  if (existing.some((branch) => branch === trimmed)) return `${trimmed} already exists.`;
  return '';
}

export function canCreateBranch(
  name: string,
  existing: string[],
  options: { canWrite: boolean; busy: boolean }
): boolean {
  if (!options.canWrite || options.busy) return false;
  return name.trim() !== '' && branchNameProblem(name, existing) === '';
}

export function describeCurrentBranch(current: string | null | undefined): string {
  const name = (current ?? '').trim();
  return name === '' ? 'no branch checked out' : name;
}

export function isCheckoutConflictError(message: string | null | undefined): boolean {
  const text = (message ?? '').trim();
  if (!text) return false;
  return /uncommitted changes would be overwritten|would be overwritten by (?:checkout|switch)|checkout_conflict|local changes.*would be overwritten|please commit your changes or stash them/i.test(
    text
  );
}

export function isMissingCheckoutError(message: string | null | undefined): boolean {
  const text = (message ?? '').trim();
  if (!text) return false;
  return /does not exist|no such file or directory|cannot find the path|checkout is unavailable|folder_unavailable|checkout_unavailable|missing on disk|checkout\/worktree deleted|cannot chdir|folder is missing|unable to read current working directory|working directory.*not found|directory.*not found/i.test(
    text
  );
}

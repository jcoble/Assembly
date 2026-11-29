import type { GitBranchItem } from '@/entities/git-repository';

const REFUSED_CHARACTERS = ['~', '^', ':', '?', '*', '[', '\\'];

export const BRANCH_NAME_LIMIT = 200;

export function filterBranches(branches: GitBranchItem[], query: string): GitBranchItem[] {
  const wanted = query.trim().toLowerCase();
  if (wanted === '') return branches;
  return branches.filter((branch) => branch.name.toLowerCase().includes(wanted));
}

export function describeBranchRow(branch: GitBranchItem): string {
  const parts = [branch.upstream ? `tracks ${branch.upstream}` : 'no remote branch'];
  if (branch.subject) parts.push(branch.subject);
  return parts.join(' · ');
}

export function branchWorktreeRoot(branch: GitBranchItem): string | null {
  return branch.isCurrent || !branch.worktreePath ? null : branch.worktreePath;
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

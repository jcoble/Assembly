import type {
  GitBranchDto,
  GitBranchListDto,
  GitChangedFileDto,
  GitCommitDto,
  GitCommitFileDto,
  GitFileDiffDto,
  GitStashDto,
  GitStatusDto
} from '@/shared/api';

export type GitStatusEntry = GitChangedFileDto;
export type GitWorkingCopyStatus = GitStatusDto;

export type DiffMode = 'unified' | 'side-by-side';

export function isDiffMode(value: string): value is DiffMode {
  return value === 'unified' || value === 'side-by-side';
}

export interface GitWorkingFile {
  relativePath: string;
  originalPath: string | null;
  status: string;
  badge: string;
  indexStatus: string;
  worktreeStatus: string;
  raw: GitChangedFileDto;
}

export interface GitWorkingStatus {
  branch: string | null;
  head: string | null;
  ahead: number;
  behind: number;
  hasUpstream: boolean;
  files: GitWorkingFile[];
  totalFiles: number;
  fingerprint: string;
  totalStaged: number | null;
  checkoutRoot: string | null;
}

export interface GitDiffRecord {
  relativePath: string;
  status: string;
  diff: string;
  isBinary: boolean;
  truncated?: boolean;
  originalContent: string | null;
  modifiedContent: string | null;
}

export interface GitCommitEntry {
  sha: string;
  shortSha: string;
  subject: string;
  body: string;
  author: string;
  committedAt: string;
  refs: string;
  parentShas: string[];
  parentCount: number;
  taskID?: string | null;
  taskSource?: string | null;
}

export interface GitCommitFileEntry {
  relativePath: string;
  originalPath?: string | null;
  status: string;
  badge: string;
}

export interface GitBranchItem {
  name: string;
  isCurrent: boolean;
  upstream: string | null;
  worktreePath: string | null;
  subject: string;
}

export interface GitBranchCatalog {
  branches: GitBranchItem[];
  remotes: string[];
  defaultBranch: string | null;
}

export interface GitStashItem {
  sha: string;
  index: number;
  label: string;
  description: string;
  branch: string | null;
  createdMs: number;
  madeByAssembly: boolean;
}

export interface GitRepositorySummaryRecord {
  projectID: string;
  projectName: string;
  repo: string;
  path: string;
  rootLabel: string;
  branch: string;
  taskID?: string | null;
  isDirty?: boolean;
  dirtyCount?: number;
  stagedCount?: number;
  unstagedCount?: number;
  untrackedCount?: number;
  dirtySinceEpochMs?: number | null;
  ahead?: number;
  behind?: number;
  hasUpstream?: boolean;
  isWorktree: boolean;
  lastCommitSha: string | null;
  lastCommitSubject: string | null;
  lastCommitAt: string | null;
  error: string | null;
}

function letterToWord(letter: string): string {
  switch (letter) {
    case 'M':
      return 'modified';
    case 'A':
      return 'added';
    case 'D':
      return 'deleted';
    case 'R':
      return 'renamed';
    case 'C':
      return 'copied';
    case 'T':
      return 'typechanged';
    case 'U':
      return 'conflicted';
    case '?':
      return 'untracked';
    default:
      return '';
  }
}

function cleanPorcelainLetter(value: string | null | undefined): string {
  const ch = (value ?? '').trim();
  return ch === '' || ch === '.' ? '' : ch;
}

export function mapGitChangedFileDto(dto: GitChangedFileDto): GitWorkingFile {
  const idx = cleanPorcelainLetter(dto.index);
  const wt = cleanPorcelainLetter(dto.worktree);

  if (idx === '?' || wt === '?') {
    return {
      relativePath: dto.path,
      originalPath: dto.originalPath ?? null,
      status: 'untracked',
      badge: '?',
      indexStatus: '?',
      worktreeStatus: '?',
      raw: dto
    };
  }

  // Jesse's decision: conflicts show as U in both Staged and Changes.
  if (idx === 'U' || wt === 'U') {
    return {
      relativePath: dto.path,
      originalPath: dto.originalPath ?? null,
      status: 'conflicted',
      badge: 'U',
      indexStatus: 'conflicted',
      worktreeStatus: 'conflicted',
      raw: dto
    };
  }

  const indexStatus = letterToWord(idx);
  const worktreeStatus = letterToWord(wt);
  const badge = wt || idx || 'M';
  const status = worktreeStatus || indexStatus || 'modified';

  return {
    relativePath: dto.path,
    originalPath: dto.originalPath ?? null,
    status,
    badge,
    indexStatus,
    worktreeStatus,
    raw: dto
  };
}

export function mapGitStatusDto(dto: GitStatusDto): GitWorkingStatus {
  return {
    branch: dto.branch ?? null,
    head: dto.head ?? null,
    ahead: dto.ahead ?? 0,
    behind: dto.behind ?? 0,
    hasUpstream: Boolean(dto.hasUpstream),
    files: (dto.files ?? []).map(mapGitChangedFileDto),
    totalFiles: dto.totalFiles ?? (dto.files ?? []).length,
    fingerprint: dto.fingerprint ?? '',
    totalStaged: dto.totalStaged ?? null,
    checkoutRoot: dto.checkoutRoot ?? null
  };
}

export function combineStagedAndUnstagedDiff(staged?: string | null, unstaged?: string | null): string {
  const s = (staged ?? '').trimEnd();
  const u = (unstaged ?? '').trimEnd();
  if (s && u) return `## Staged\n${s}\n\n## Working tree\n${u}`;
  return s || u;
}

export function mapGitFileDiffDto(dto: GitFileDiffDto, fallbackStatus = 'modified'): GitDiffRecord {
  return {
    relativePath: dto.path,
    status: fallbackStatus,
    diff: combineStagedAndUnstagedDiff(dto.staged, dto.unstaged),
    isBinary: Boolean(dto.binary),
    truncated: Boolean(dto.truncated),
    originalContent: null,
    modifiedContent: null
  };
}

export function mapGitCommitDto(dto: GitCommitDto): GitCommitEntry {
  const parents = Array.isArray(dto.parents) ? dto.parents : [];
  const refs = Array.isArray(dto.refs) ? dto.refs.join(', ') : '';
  return {
    sha: dto.sha,
    shortSha: dto.shortSha || dto.sha.slice(0, 7),
    subject: dto.subject ?? '',
    body: dto.body ?? '',
    author: dto.author ?? '',
    committedAt: dto.committedAt ?? '',
    refs,
    parentShas: parents,
    parentCount: parents.length
  };
}

export function mapGitCommitFileDto(dto: GitCommitFileDto): GitCommitFileEntry {
  const badge = (dto.letter ?? 'M').trim().slice(0, 1) || 'M';
  return {
    relativePath: dto.path,
    originalPath: dto.originalPath ?? null,
    badge,
    status: letterToWord(badge) || 'modified'
  };
}

export function mapGitBranchListDto(dto: GitBranchListDto): GitBranchCatalog {
  return {
    branches: (dto.branches ?? []).map((b: GitBranchDto) => ({
      name: b.name,
      isCurrent: Boolean(b.current),
      upstream: b.upstream ?? null,
      worktreePath: b.worktreeFolder ?? null,
      subject: b.subject ?? ''
    })),
    remotes: dto.remotes ?? [],
    defaultBranch: dto.defaultBranch ?? null
  };
}

export function mapGitStashDto(dto: GitStashDto, index: number): GitStashItem {
  return {
    sha: dto.sha,
    index,
    label: `stash@{${index}}`,
    description: dto.message || `stash@{${index}}`,
    branch: dto.branch ?? null,
    createdMs: dto.createdMs,
    madeByAssembly: Boolean(dto.madeByAssembly)
  };
}

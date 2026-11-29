import {
  hasGitFileUnstagedChanges,
  isGitFileStaged,
  isGitFileUntracked,
  type GitWorkingFile,
  type GitWorkingStatus
} from '@/entities/git-repository';

export interface SourceControlSection {
  id: 'staged' | 'changed' | 'untracked';
  label: string;
  files: GitWorkingFile[];
}

export interface SourceControlDiffstat {
  filesChanged: number;
  untracked: number;
}

function byPath(left: GitWorkingFile, right: GitWorkingFile): number {
  return left.relativePath.localeCompare(right.relativePath);
}

/**
 * Staged, Changes, and Untracked in commit order.
 * Conflicts (`badge === 'U'`) have both `indexStatus` and `worktreeStatus` set to `'conflicted'`,
 * so they appear as `U` in both Staged and Changes per product decision.
 */
export function sourceControlSections(status: GitWorkingStatus | null): SourceControlSection[] {
  const files = status?.files ?? [];
  return [
    {
      id: 'staged',
      label: 'Staged',
      files: files.filter(isGitFileStaged).sort(byPath)
    },
    {
      id: 'changed',
      label: 'Changes',
      files: files
        .filter((file) => !isGitFileUntracked(file) && hasGitFileUnstagedChanges(file))
        .sort(byPath)
    },
    {
      id: 'untracked',
      label: 'Untracked',
      files: files.filter(isGitFileUntracked).sort(byPath)
    }
  ];
}

export function discardAllUntrackedCount(status: GitWorkingStatus | null): number {
  const files = status?.files ?? [];
  const tracked = files.filter((file) => !isGitFileUntracked(file)).length;
  return (status?.totalFiles ?? files.length) - tracked;
}

export function sourceControlDiffstat(status: GitWorkingStatus | null): SourceControlDiffstat {
  const files = status?.files ?? [];
  return {
    filesChanged: status?.totalFiles ?? files.length,
    untracked: files.filter(isGitFileUntracked).length
  };
}

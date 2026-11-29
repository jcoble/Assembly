export interface GitChangedFileDto {
  path: string;
  originalPath?: string | null;
  index: string;
  worktree: string;
  revision?: string | null;
}

export interface GitStatusDto {
  branch?: string | null;
  head?: string | null;
  ahead: number;
  behind: number;
  hasUpstream: boolean;
  files: GitChangedFileDto[];
  totalFiles: number;
  fingerprint: string;
}

export interface GitWriteResultDto {
  message: string;
  status: GitStatusDto;
}

export interface GitFileDiffDto {
  path: string;
  staged?: string | null;
  unstaged?: string | null;
  binary?: boolean;
  truncated?: boolean;
}

export interface GitBranchDto {
  name: string;
  current: boolean;
  upstream?: string | null;
  worktreeFolder?: string | null;
  subject?: string | null;
}

export interface GitOperationStatusDto {
  operationId: string;
  instanceId: string;
  machine: string;
  version: number;
  state: string;
  result?: unknown;
  error?: unknown;
}

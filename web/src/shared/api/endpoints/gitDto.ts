export interface ExpectedSourceDto {
  machine: string;
  generation: number;
  routeMachine: string | null;
}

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
  totalStaged?: number | null;
  checkoutRoot?: string | null;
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

export interface GitBranchDiffDto {
  base: string;
  diff: string;
  truncated: boolean;
}

export interface GitBranchDto {
  name: string;
  current: boolean;
  upstream?: string | null;
  worktreeFolder?: string | null;
  subject?: string | null;
}

export interface GitBranchListDto {
  branches: GitBranchDto[];
  remotes: string[];
  defaultBranch?: string | null;
}

export interface GitStashDto {
  sha: string;
  message: string;
  branch?: string | null;
  createdMs: number;
  madeByAssembly: boolean;
}

export interface GitCommitDto {
  shortSha: string;
  sha: string;
  subject: string;
  body: string;
  author: string;
  committedAt: string;
  refs: string[];
  parents: string[];
}

export interface GitHistoryPageDto {
  commits: GitCommitDto[];
  nextCursor?: string | null;
}

export interface GitCommitFileDto {
  path: string;
  originalPath?: string | null;
  letter: string;
}

export interface PullRequestSummaryDto {
  repository: string;
  localRoot?: string | null;
  number: number;
  title: string;
  url: string;
  isDraft: boolean;
  updatedAt: string;
  state: string;
  author: string;
  headBranch: string;
  baseBranch: string;
}

export interface PullRequestPageDto {
  items: PullRequestSummaryDto[];
  cursor?: string | null;
  total: number;
}

export interface PullRequestCommentDto {
  id: string;
  author: string;
  body: string;
  createdAt: string;
  path?: string | null;
  line?: number | null;
  side?: string | null;
  replyToId?: number | null;
}

export interface PullRequestReviewDto {
  author: string;
  body: string;
  state: string;
  submittedAt: string;
}

export interface PullRequestCheckDto {
  name: string;
  status: string;
  conclusion: string;
  url: string;
}

export interface PullRequestCommitDto {
  oid: string;
  headline: string;
  author: string;
  committedAt: string;
}

export interface PullRequestFileDto {
  path: string;
  previousPath?: string | null;
  status: string;
  additions: number;
  deletions: number;
  patch?: string | null;
  patchOmitted?: boolean;
}

export interface PullRequestTimelineDto {
  kind: string;
  author: string;
  body: string;
  createdAt: string;
  sha?: string | null;
  commentId?: string | null;
}

export interface PullRequestDetailDto {
  repository: string;
  localRoot: string;
  number: number;
  title: string;
  body: string;
  url: string;
  author: string;
  headBranch: string;
  baseBranch: string;
  headSha: string;
  baseSha: string;
  state: string;
  isDraft: boolean;
  mergeable: string;
  reviewDecision: string;
  createdAt: string;
  mergedAt: string;
  mergedBy: string;
  closedAt: string;
  commits: PullRequestCommitDto[];
  comments: PullRequestCommentDto[];
  reviews: PullRequestReviewDto[];
  reviewers: string[];
  checks: PullRequestCheckDto[];
  files: PullRequestFileDto[];
  moreFiles: boolean;
  timeline: PullRequestTimelineDto[];
}

export interface PrFileContextDto {
  path: string;
  patch: string;
  binary: boolean;
  truncated: boolean;
}

export interface PullRequestCreatedDto {
  number: number;
  url: string;
  head: string;
}

export interface PullRequestDraftDto {
  title: string;
  description: string;
}

export interface ReviewLineCommentDto {
  path: string;
  line: number;
  side: 'LEFT' | 'RIGHT' | string;
  body: string;
}

export interface ReviewDraftDto {
  body: string;
  comments: ReviewLineCommentDto[];
}

export interface GitOperationHostDto {
  instanceId: string;
  machine: string;
}

export interface GitOperationStatusDto {
  operationId: string;
  instanceId: string;
  machine: string;
  version: number;
  state: string;
  result?: unknown;
  error?: string | null;
}

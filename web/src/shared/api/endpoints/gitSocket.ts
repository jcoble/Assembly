import { socketClient } from '../socket/socketClient';
import type {
  ExpectedSourceDto,
  GitBranchDiffDto,
  GitBranchListDto,
  GitChangedFileDto,
  GitCommitFileDto,
  GitFileDiffDto,
  GitHistoryPageDto,
  GitStashDto,
  GitStatusDto,
  GitWriteResultDto,
  PrFileContextDto,
  PullRequestDetailDto,
  PullRequestPageDto
} from './gitDto';

export interface GitCheckoutGuardArgs {
  expectedSource?: ExpectedSourceDto | null;
  checkoutPath?: string | null;
  expectedCheckoutRoot?: string | null;
}

function compactArgs(raw: object): Record<string, unknown> {
  const out: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(raw)) {
    if (value !== undefined) out[key] = value;
  }
  return out;
}

export async function fetchGitCheckouts(
  session: string,
  options: { signal?: AbortSignal; key?: string; expectedSource?: ExpectedSourceDto | null } = {}
): Promise<{ sessionRoot: string; worktrees: { path: string; branch?: string | null }[] }> {
  return await socketClient.call(
    'git',
    'checkouts',
    compactArgs({ session, expectedSource: options.expectedSource }),
    { signal: options.signal, key: options.key }
  );
}

export async function fetchGitStatus(
  session: string,
  options: { signal?: AbortSignal; key?: string } & GitCheckoutGuardArgs = {}
): Promise<GitStatusDto> {
  return await socketClient.call<GitStatusDto>(
    'git',
    'status',
    compactArgs({
      session,
      expectedSource: options.expectedSource,
      checkoutPath: options.checkoutPath,
      expectedCheckoutRoot: options.expectedCheckoutRoot
    }),
    { signal: options.signal, key: options.key }
  );
}

export async function fetchGitInUse(
  session: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ session?: string | null }> {
  return await socketClient.call('git', 'inUse', { session }, options);
}

export async function fetchGitDiff(
  args: { session: string; path: string; originalPath?: string } & GitCheckoutGuardArgs,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<GitFileDiffDto> {
  return await socketClient.call<GitFileDiffDto>('git', 'diff', compactArgs(args), options);
}

export async function fetchGitBranchDiff(
  session: string,
  options: { signal?: AbortSignal; key?: string } & GitCheckoutGuardArgs = {}
): Promise<GitBranchDiffDto> {
  return await socketClient.call<GitBranchDiffDto>(
    'git',
    'branchDiff',
    compactArgs({
      session,
      expectedSource: options.expectedSource,
      checkoutPath: options.checkoutPath,
      expectedCheckoutRoot: options.expectedCheckoutRoot
    }),
    { signal: options.signal, key: options.key }
  );
}

export async function fetchGitBranches(
  session: string,
  options: { signal?: AbortSignal; key?: string; expectedSource?: ExpectedSourceDto | null } = {}
): Promise<GitBranchListDto> {
  return await socketClient.call<GitBranchListDto>(
    'git',
    'branches',
    compactArgs({ session, expectedSource: options.expectedSource }),
    { signal: options.signal, key: options.key }
  );
}

export async function fetchGitStashes(
  session: string,
  options: { signal?: AbortSignal; expectedSource?: ExpectedSourceDto | null } = {}
): Promise<GitStashDto[]> {
  return await socketClient.call<GitStashDto[]>(
    'git',
    'stashes',
    compactArgs({ session, expectedSource: options.expectedSource }),
    { signal: options.signal }
  );
}

export async function fetchGitHistory(
  args: { session: string; cursor?: string | null; path?: string | null } & GitCheckoutGuardArgs,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<GitHistoryPageDto> {
  return await socketClient.call<GitHistoryPageDto>('git', 'history', compactArgs(args), options);
}

export async function fetchGitCommitFiles(
  args: { session: string; sha: string } & GitCheckoutGuardArgs,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<GitCommitFileDto[]> {
  return await socketClient.call<GitCommitFileDto[]>('git', 'commitFiles', compactArgs(args), options);
}

export async function fetchGitCommitDiff(
  args: { session: string; sha: string; path: string } & GitCheckoutGuardArgs,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<GitFileDiffDto> {
  return await socketClient.call<GitFileDiffDto>('git', 'commitDiff', compactArgs(args), options);
}

export async function stageGitPaths(
  args: {
    session: string;
    paths?: string[];
    expectedFingerprint?: string;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'stage', compactArgs(args), options);
}

export async function unstageGitPaths(
  args: {
    session: string;
    paths?: string[];
    expectedFingerprint?: string;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'unstage', compactArgs(args), options);
}

export async function discardGitPaths(
  args: {
    session: string;
    tracked?: string[];
    untracked?: string[];
    expected?: GitChangedFileDto[];
    expectedFingerprint?: string;
    includeUntracked?: boolean;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'discard', compactArgs(args), options);
}

export async function commitGitChanges(
  args: {
    session: string;
    message: string;
    amend?: boolean;
    expectedHead?: string | null;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>(
    'git',
    'commit',
    compactArgs({ amend: false, ...args }),
    options
  );
}

export async function addGitRemote(
  args: {
    session: string;
    name: string;
    url: string;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'addRemote', compactArgs(args), options);
}

export async function initGitRepository(
  session: string,
  options: {
    signal?: AbortSignal;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>(
    'git',
    'init',
    compactArgs({
      session,
      expectedSource: options.expectedSource,
      expectedCheckoutRoot: options.expectedCheckoutRoot
    }),
    { signal: options.signal }
  );
}

export async function createGitBranch(
  args: {
    session: string;
    name: string;
    expectedHead?: string | null;
    create?: boolean;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>(
    'git',
    'createBranch',
    compactArgs({ create: true, ...args }),
    options
  );
}

export async function switchGitBranch(
  args: {
    session: string;
    name: string;
    expectedHead?: string | null;
    create?: boolean;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>(
    'git',
    'switchBranch',
    compactArgs({ create: false, ...args }),
    options
  );
}

export async function stashGitChanges(
  args: {
    session: string;
    message?: string;
    includeUntracked?: boolean;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>(
    'git',
    'stash',
    compactArgs({ message: '', includeUntracked: true, ...args }),
    options
  );
}

export async function applyGitStash(
  args: {
    session: string;
    sha: string;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'applyStash', compactArgs(args), options);
}

export async function dropGitStash(
  args: {
    session: string;
    sha: string;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'dropStash', compactArgs(args), options);
}

export type PullRequestWireState = 'open' | 'mine' | 'review' | 'merged' | 'closed' | 'all';

export interface RevealInFinderResultDto {
  revealed: boolean;
  path: string;
}

export async function fetchPullRequests(
  args: {
    session?: string | null;
    repositories?: string[] | null;
    state: PullRequestWireState;
    search?: string | null;
    cursor?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<PullRequestPageDto> {
  return await socketClient.call<PullRequestPageDto>('git', 'prs', compactArgs(args), options);
}

export async function fetchPullRequestDetail(
  args: {
    session?: string | null;
    number: number;
    projectId?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<PullRequestDetailDto> {
  return await socketClient.call<PullRequestDetailDto>('git', 'pr', compactArgs(args), {
    channel: 'bulk',
    ...options
  });
}

export async function fetchPullRequestFile(
  args: {
    session?: string | null;
    number: number;
    path: string;
    baseSha: string;
    headSha: string;
    projectId?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<PrFileContextDto> {
  return await socketClient.call<PrFileContextDto>('git', 'prFile', compactArgs(args), {
    channel: 'bulk',
    ...options
  });
}

export async function revealPathInHost(
  path: string,
  options: { machine?: string | null; signal?: AbortSignal } = {}
): Promise<RevealInFinderResultDto> {
  return await socketClient.call<RevealInFinderResultDto>(
    'native',
    'revealInFinder',
    compactArgs({ path, machine: options.machine }),
    { signal: options.signal }
  );
}

import { socketClient } from '../socket/socketClient';
import type { GitBranchDto, GitFileDiffDto, GitStatusDto, GitWriteResultDto } from './gitDto';

export async function fetchGitCheckouts(session: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ sessionRoot: string; worktrees: { path: string; branch?: string | null }[] }> {
  return await socketClient.call('git', 'checkouts', { session }, options);
}

export async function fetchGitStatus(session: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<GitStatusDto> {
  return await socketClient.call<GitStatusDto>('git', 'status', { session }, options);
}

export async function fetchGitInUse(session: string, options: { signal?: AbortSignal } = {}): Promise<{ session?: string | null }> {
  return await socketClient.call('git', 'inUse', { session }, options);
}

export async function fetchGitDiff(args: { session: string; path: string; originalPath?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<GitFileDiffDto> {
  return await socketClient.call<GitFileDiffDto>('git', 'diff', { ...args }, options);
}

export async function fetchGitBranchDiff(session: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ base: string; diff: string; truncated: boolean }> {
  return await socketClient.call('git', 'branchDiff', { session }, options);
}

export async function fetchGitBranches(session: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ branches: GitBranchDto[]; remotes: string[]; defaultBranch?: string | null }> {
  return await socketClient.call('git', 'branches', { session }, options);
}

export async function fetchGitStashes(session: string, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>[]> {
  return await socketClient.call('git', 'stashes', { session }, options);
}

export async function fetchGitHistory(args: { session: string; cursor?: string; path?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ commits: Record<string, unknown>[]; nextCursor?: string | null }> {
  return await socketClient.call('git', 'history', { ...args }, options);
}

export async function fetchGitCommitFiles(args: { session: string; sha: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ path: string; originalPath?: string | null; letter: string }[]> {
  return await socketClient.call('git', 'commitFiles', args, options);
}

export async function fetchGitCommitDiff(args: { session: string; sha: string; path: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<GitFileDiffDto> {
  return await socketClient.call<GitFileDiffDto>('git', 'commitDiff', args, options);
}

export async function stageGitPaths(args: { session: string; paths?: string[]; expectedFingerprint?: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'stage', { ...args }, options);
}

export async function unstageGitPaths(args: { session: string; paths?: string[]; expectedFingerprint?: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'unstage', { ...args }, options);
}

export async function discardGitPaths(args: { session: string; tracked?: string[]; untracked?: string[]; expectedFingerprint?: string; includeUntracked?: boolean }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'discard', { ...args }, options);
}

export async function commitGitChanges(args: { session: string; message: string; amend?: boolean; expectedHead?: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'commit', { amend: false, ...args }, options);
}

export async function addGitRemote(args: { session: string; name: string; url: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'addRemote', args, options);
}

export async function initGitRepository(session: string, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'init', { session }, options);
}

export async function createGitBranch(args: { session: string; name: string; expectedHead?: string; create?: boolean }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'createBranch', { create: true, ...args }, options);
}

export async function switchGitBranch(args: { session: string; name: string; expectedHead?: string; create?: boolean }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'switchBranch', { create: false, ...args }, options);
}

export async function stashGitChanges(args: { session: string; message?: string; includeUntracked?: boolean }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'stash', { ...args }, options);
}

export async function applyGitStash(args: { session: string; sha: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'applyStash', args, options);
}

export async function dropGitStash(args: { session: string; sha: string }, options: { signal?: AbortSignal } = {}): Promise<GitWriteResultDto> {
  return await socketClient.call<GitWriteResultDto>('git', 'dropStash', args, options);
}

export async function fetchPullRequests(args: Record<string, unknown>, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('git', 'prs', args, options);
}

export async function fetchPullRequestDetail(args: { session?: string; number: number; projectId?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('git', 'pr', { ...args }, { channel: 'bulk', ...options });
}

export async function fetchPullRequestFile(args: { session?: string; number: number; path: string; baseSha: string; headSha: string; projectId?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('git', 'prFile', { ...args }, { channel: 'bulk', ...options });
}

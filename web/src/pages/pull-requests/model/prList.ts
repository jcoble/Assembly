export interface PullRequestListRow {
  number: number;
  title: string;
  url: string;
  headBranch: string;
  isDraft: boolean;
  checks: string;
  checkSummary: string;
}

export type PullRequestListState = 'idle' | 'loading' | 'ready' | 'failed' | 'no-gh';

export interface PullRequestListModel {
  state: PullRequestListState;
  pullRequests: PullRequestListRow[];
  error: string;
}

export const NO_GH_MESSAGE = 'GitHub CLI (`gh`) is not installed or not on PATH';
export const NO_GH_HINT =
  'Install it with `brew install gh`, then sign in with `gh auth login`.';

export function createPullRequestListModel(): PullRequestListModel {
  return { state: 'idle', pullRequests: [], error: '' };
}

export function beginPullRequestListLoad(model: PullRequestListModel): PullRequestListModel {
  return { ...model, state: 'loading', error: '' };
}

export function finishPullRequestListLoad(
  model: PullRequestListModel,
  pullRequests: PullRequestListRow[]
): PullRequestListModel {
  return { ...model, state: 'ready', pullRequests, error: '' };
}

export function isMissingGhError(error: unknown): boolean {
  const message = (error instanceof Error ? error.message : String(error ?? '')).toLowerCase();
  return (
    message.includes('gh') &&
    (message.includes('not installed') || message.includes('not on path'))
  );
}

export function failPullRequestList(
  model: PullRequestListModel,
  error: unknown
): PullRequestListModel {
  if (isMissingGhError(error)) {
    return { ...model, state: 'no-gh', pullRequests: [], error: NO_GH_MESSAGE };
  }
  const message = error instanceof Error ? error.message : String(error ?? '');
  return {
    ...model,
    state: 'failed',
    error: message.trim() === '' ? 'Could not read the open pull requests.' : message.trim()
  };
}

export function describePullRequestRow(pullRequest: PullRequestListRow): string {
  const parts: string[] = [];
  if (pullRequest.isDraft) parts.push('Draft');
  parts.push(pullRequest.headBranch || 'unknown branch');
  parts.push(describeChecks(pullRequest));
  return parts.join(' · ');
}

export function describeChecks(pullRequest: PullRequestListRow): string {
  if (pullRequest.checks === 'none') return 'no checks';
  if (pullRequest.checkSummary) return pullRequest.checkSummary;
  return `checks ${pullRequest.checks}`;
}

export function checkTone(
  pullRequest: PullRequestListRow
): 'good' | 'bad' | 'attention' | 'quiet' {
  if (pullRequest.checks === 'failing') return 'bad';
  if (pullRequest.checks === 'pending') return 'attention';
  if (pullRequest.checks === 'passing') return 'good';
  return 'quiet';
}

export function describePullRequestListSummary(model: PullRequestListModel): string {
  if (model.state === 'loading') return 'Reading open pull requests…';
  if (model.state === 'no-gh') return NO_GH_MESSAGE;
  if (model.state === 'failed') return model.error;
  if (model.state === 'idle') return '';
  const count = model.pullRequests.length;
  if (count === 0) return 'No open pull requests.';
  return count === 1 ? '1 open pull request' : `${count} open pull requests`;
}

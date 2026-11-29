import type { PullRequestCheckDto, PullRequestCommentDto, PullRequestDetailDto, PullRequestReviewDto } from '@/shared/api';

export type PullRequestMergeMethod = 'merge' | 'squash' | 'rebase';

export interface PullRequestReviewLine {
  path: string;
  line: number;
  side: 'LEFT' | 'RIGHT';
  body: string;
}

export interface PendingPullRequestReview {
  repository: string;
  number: number;
  expectedHeadSha: string;
  body: string;
  comments: PullRequestReviewLine[];
}

export interface PendingPullRequestMerge {
  repository: string;
  number: number;
  title: string;
  headBranch: string;
  baseBranch: string;
  expectedHeadSha: string;
  expectedBaseSha: string;
  method: PullRequestMergeMethod;
}

export type ActivityRow =
  | { kind: 'opened' | 'merged' | 'closed'; key: string; at: string; author: string }
  | { kind: 'commit'; key: string; at: string; author: string; oid: string; headline: string }
  | { kind: 'comment'; key: string; at: string; comment: PullRequestCommentDto }
  | { kind: 'review'; key: string; at: string; review: PullRequestReviewDto };

export function activityRows(pr: PullRequestDetailDto): ActivityRow[] {
  const rows: ActivityRow[] = [
    { kind: 'opened', key: 'opened', at: pr.createdAt, author: pr.author }
  ];
  for (const commit of pr.commits ?? []) {
    rows.push({
      kind: 'commit',
      key: `commit-${commit.oid}`,
      at: commit.committedAt,
      author: commit.author,
      oid: commit.oid,
      headline: commit.headline
    });
  }
  for (const comment of pr.comments ?? []) {
    rows.push({
      kind: 'comment',
      key: `comment-${comment.id}`,
      at: comment.createdAt,
      comment
    });
  }
  (pr.reviews ?? []).forEach((review, index) => {
    if (review.body.trim() || review.state !== 'COMMENTED') {
      rows.push({
        kind: 'review',
        key: `review-${index}`,
        at: review.submittedAt,
        review
      });
    }
  });
  if (pr.mergedAt) {
    rows.push({ kind: 'merged', key: 'merged', at: pr.mergedAt, author: pr.mergedBy });
  } else if (pr.closedAt) {
    rows.push({ kind: 'closed', key: 'closed', at: pr.closedAt, author: '' });
  }
  return rows.sort((left, right) => left.at.localeCompare(right.at));
}

export function avatarUrl(login: string): string {
  return `https://github.com/${encodeURIComponent(login)}.png?size=40`;
}

export function repoName(repository: string): string {
  return repository.split('/').at(-1) ?? repository;
}

export function mergeMethodLabel(method: PullRequestMergeMethod): string {
  return method === 'squash'
    ? 'Squash and merge'
    : method === 'rebase'
      ? 'Rebase and merge'
      : 'Create merge commit';
}

export function prState(pr: { isDraft: boolean; state: string } | null): {
  label: string;
  tone: string;
} {
  if (!pr?.state) return { label: '', tone: 'idle' };
  const state = pr.state.toUpperCase();
  if (state === 'MERGED') return { label: 'Merged', tone: 'merged' };
  if (state === 'CLOSED') return { label: 'Closed', tone: 'bad' };
  if (pr.isDraft) return { label: 'Draft', tone: 'idle' };
  return { label: 'Open', tone: 'good' };
}

export function prCheckTone(check: PullRequestCheckDto): string {
  const value = (check.conclusion || check.status).toLowerCase();
  if (value === 'success' || value === 'neutral' || value === 'skipped') return 'good';
  if (/fail|error|cancel|timed_out|action_required/.test(value)) return 'bad';
  return 'attention';
}

export function summarizeChecks(checks: readonly PullRequestCheckDto[]): string {
  if (checks.length === 0) return 'No checks';
  const passing = checks.filter((check) => prCheckTone(check) === 'good').length;
  const failing = checks.filter((check) => prCheckTone(check) === 'bad').length;
  return failing
    ? `${failing} failing`
    : passing === checks.length
      ? 'All passing'
      : `${passing} of ${checks.length} passing`;
}

export type PullRequestState = 'open' | 'merged' | 'closed' | 'all';
export type PullRequestScope = 'everyone' | 'mine' | 'needs-review';
export type DotnetPullRequestState = 'open' | 'mine' | 'review';

const STATE_TERMS: Record<PullRequestState, string> = {
  open: 'is:open',
  merged: 'is:merged',
  closed: 'is:closed is:unmerged',
  all: ''
};

const SCOPE_TERMS: Record<PullRequestScope, string> = {
  everyone: '',
  mine: 'author:@me',
  'needs-review': 'review-requested:@me'
};

const PLAIN_WORD = /^[\w./-]+$/;

export function pullRequestSearchQuery(
  state: PullRequestState,
  scope: PullRequestScope,
  text: string
): string {
  const trimmed = text.trim();
  const number = /^#?(\d+)$/.exec(trimmed);
  if (number) return `${number[1]} sort:updated-desc`;
  let quoted = false;
  const words = trimmed
    .split(/\s+/)
    .filter(Boolean)
    .map((word) => {
      const plain = !quoted && PLAIN_WORD.test(word);
      if ((word.match(/"/g) ?? []).length % 2 === 1) quoted = !quoted;
      return plain ? `(${word} OR head:${word} OR author:${word})` : word;
    });
  return [STATE_TERMS[state], SCOPE_TERMS[scope], ...words, 'sort:updated-desc']
    .filter(Boolean)
    .join(' ');
}

/**
 * `.NET` `git/prs` currently supports `state: 'open' | 'mine' | 'review'` (always open PRs).
 * Returns `null` when the user chose `'merged' | 'closed' | 'all'` so the caller can invoke `backendGap`.
 */
export function dotnetPullRequestState(
  state: PullRequestState,
  scope: PullRequestScope
): DotnetPullRequestState | null {
  if (state !== 'open') return null;
  if (scope === 'mine') return 'mine';
  if (scope === 'needs-review') return 'review';
  return 'open';
}

export function githubRepositorySlug(repoKey: string | null | undefined): string | null {
  const raw = (repoKey ?? '').trim();
  if (!raw.toLowerCase().startsWith('github.com/')) return null;
  const slug = raw.slice('github.com/'.length).replace(/\.git$/i, '').replace(/\/+$/, '');
  return slug.includes('/') ? slug : null;
}

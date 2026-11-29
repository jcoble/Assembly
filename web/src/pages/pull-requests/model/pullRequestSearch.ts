export type PullRequestState = 'open' | 'merged' | 'closed' | 'all';
export type PullRequestScope = 'everyone' | 'mine' | 'needs-review';
export type DotnetPullRequestState = 'open' | 'mine' | 'review' | 'merged' | 'closed' | 'all';

export const ACTIVE_REMOTE_TARGET_FILTER = '__active_remote_target__';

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

function expandSearchWords(trimmed: string): string[] {
  let quoted = false;
  return trimmed
    .split(/\s+/)
    .filter(Boolean)
    .map((word) => {
      const plain = !quoted && PLAIN_WORD.test(word);
      if ((word.match(/"/g) ?? []).length % 2 === 1) quoted = !quoted;
      return plain ? `(${word} OR head:${word} OR author:${word})` : word;
    });
}

export function pullRequestSearchQuery(
  state: PullRequestState,
  scope: PullRequestScope,
  text: string
): string {
  const trimmed = text.trim();
  const number = /^#?(\d+)$/.exec(trimmed);
  if (number) return `${number[1]} sort:updated-desc`;
  const words = expandSearchWords(trimmed);
  return [STATE_TERMS[state], SCOPE_TERMS[scope], ...words, 'sort:updated-desc']
    .filter(Boolean)
    .join(' ');
}

export function dotnetPullRequestState(
  state: PullRequestState,
  scope: PullRequestScope
): DotnetPullRequestState {
  if (state === 'open') {
    if (scope === 'mine') return 'mine';
    if (scope === 'needs-review') return 'review';
    return 'open';
  }
  return state;
}

/**
 * Builds the `.NET` `git/prs` `(state, search)` pair matching `mac-command-bar`'s GitHub query
 * semantics: PR numbers search across all states, plain words expand to title/branch/author,
 * scope qualifiers work across every state, and results sort newest-updated first.
 */
export function dotnetPullRequestQuery(
  state: PullRequestState,
  scope: PullRequestScope,
  text: string
): { state: DotnetPullRequestState; search: string } {
  const trimmed = text.trim();
  const number = /^#?(\d+)$/.exec(trimmed);
  if (number) {
    return { state: 'all', search: `${number[1]} sort:updated-desc` };
  }
  const wireState = dotnetPullRequestState(state, scope);
  const extraScope = wireState === 'mine' || wireState === 'review' ? '' : SCOPE_TERMS[scope];
  const words = expandSearchWords(trimmed);
  return {
    state: wireState,
    search: [extraScope, ...words, 'sort:updated-desc'].filter(Boolean).join(' ')
  };
}

export function githubRepositorySlug(repoKey: string | null | undefined): string | null {
  const raw = (repoKey ?? '').trim();
  if (!raw.toLowerCase().startsWith('github.com/')) return null;
  const slug = raw.slice('github.com/'.length).replace(/\.git$/i, '').replace(/\/+$/, '');
  return slug.includes('/') ? slug : null;
}

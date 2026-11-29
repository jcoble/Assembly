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

export interface PullRequestProjectCandidate {
  id: string;
  machine: string;
  rootPath: string;
  slug: string;
}

export interface PullRequestOwnerTargetHint {
  machine: string;
  projectId?: string | null;
}

export interface ResolvedPullRequestOwner {
  id: string;
  machine: string;
  rootPath: string;
}

function toOwner(entry: PullRequestProjectCandidate): ResolvedPullRequestOwner {
  return { id: entry.id, machine: entry.machine, rootPath: entry.rootPath };
}

/**
 * Resolves the owning project for PR detail/file/mutation calls in lockstep with
 * the active PR list filter so choosing "All local projects" stays on a local
 * project owner even when the active session target is on a remote machine.
 */
export function resolvePullRequestOwnerProject(args: {
  repository: string;
  projectFilter: string;
  projects: readonly PullRequestProjectCandidate[];
  target: PullRequestOwnerTargetHint | null;
}): ResolvedPullRequestOwner | null {
  if (args.projectFilter === ACTIVE_REMOTE_TARGET_FILTER) return null;
  const lower = args.repository.toLowerCase();

  if (args.projectFilter !== '') {
    const chosen = args.projects.find((entry) => entry.id === args.projectFilter);
    if (!chosen) return null;
    return chosen.slug.toLowerCase() === lower ? toOwner(chosen) : null;
  }

  const localProjects = args.projects.filter((entry) => entry.machine === 'local');
  if (localProjects.length > 0) {
    if (args.target?.machine === 'local' && args.target.projectId) {
      const activeLocal = localProjects.find(
        (entry) => entry.id === args.target?.projectId && entry.slug.toLowerCase() === lower
      );
      if (activeLocal) return toOwner(activeLocal);
    }
    const localMatch = localProjects.find((entry) => entry.slug.toLowerCase() === lower);
    return localMatch ? toOwner(localMatch) : null;
  }

  if (args.target?.projectId) {
    const byTarget = args.projects.find(
      (entry) =>
        entry.id === args.target?.projectId &&
        entry.machine === args.target.machine &&
        entry.slug.toLowerCase() === lower
    );
    if (byTarget) return toOwner(byTarget);
  }
  const anyMatch = args.projects.find((entry) => entry.slug.toLowerCase() === lower);
  return anyMatch ? toOwner(anyMatch) : null;
}

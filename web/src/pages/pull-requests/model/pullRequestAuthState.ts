/**
 * Pure state transitions for PullRequestWorkspace when GitHub OAuth state changes
 * (sign-in, sign-out, token revocation). Clears any open PR detail selection on sign-out
 * so the inline Sign in to GitHub CTA renders immediately instead of a stale detail header.
 */

export interface PullRequestSelectionLink {
  repository: string;
  number: number;
}

export interface PullRequestWorkspaceAuthState<TItem> {
  items: TItem[];
  cursor: string | null;
  totalCount: number;
  error: string | null;
  needsGitHubSignIn: boolean;
  loaded: boolean;
  selected: TItem | null;
  link: PullRequestSelectionLink | null;
}

export function reconcilePullRequestWorkspaceAuth<TItem>(
  current: PullRequestWorkspaceAuthState<TItem>,
  auth: { connected: boolean; state: string | null }
): { next: PullRequestWorkspaceAuthState<TItem>; reload: boolean } {
  if (auth.connected && current.needsGitHubSignIn) {
    return {
      next: { ...current, needsGitHubSignIn: false },
      reload: true
    };
  }
  const signedOut = auth.state === 'unconfigured' || auth.state === 'unauthorized';
  const hasVisibleContent =
    current.loaded ||
    current.selected !== null ||
    current.link !== null ||
    current.items.length > 0;
  if (!auth.connected && signedOut && hasVisibleContent) {
    return {
      next: {
        ...current,
        needsGitHubSignIn: true,
        items: [],
        cursor: null,
        totalCount: 0,
        error: null,
        selected: null,
        link: null
      },
      reload: false
    };
  }
  return { next: current, reload: false };
}

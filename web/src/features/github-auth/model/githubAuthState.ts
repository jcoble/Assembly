/**
 * Pure GitHub OAuth connection predicates, error mapping, and deep-link event listener.
 * Zero external runtime imports so Node unit tests can exercise behavior directly.
 */

export const GITHUB_NOT_SIGNED_IN_CODE = 'github_not_signed_in';

export interface GitHubAccountSnapshot {
  login: string;
  hasToken: boolean;
  generation: number;
  state: string;
  error: string | null;
}

export interface GitHubOAuthCallbackPayload {
  state: string;
  claimCode: string;
}

export function isGitHubConnected(settings: GitHubAccountSnapshot | null): boolean {
  return Boolean(settings && settings.hasToken && settings.state === 'connected');
}

export function isGitHubNotSignedInError(error: unknown): boolean {
  if (!error) return false;
  if (typeof error === 'object' && 'code' in error) {
    if ((error as { code?: unknown }).code === GITHUB_NOT_SIGNED_IN_CODE) return true;
  }
  const text = (error instanceof Error ? error.message : String(error)).toLowerCase();
  return text.includes(GITHUB_NOT_SIGNED_IN_CODE) || text.includes('sign in to github');
}

export function formatGitHubError(error: unknown): string {
  const code =
    error &&
    typeof error === 'object' &&
    'code' in error &&
    typeof (error as { code?: unknown }).code === 'string'
      ? (error as { code: string }).code
      : '';
  switch (code) {
    case GITHUB_NOT_SIGNED_IN_CODE:
      return 'Sign in to GitHub to view and manage pull requests.';
    case 'stale_oauth':
      return 'That GitHub sign-in expired or was replaced. Start sign-in again.';
    case 'oauth_expired':
      return 'That GitHub device code expired. Start sign-in again.';
    case 'oauth_denied':
      return 'GitHub sign-in was cancelled in your browser.';
    case 'oauth_failed':
      return 'GitHub sign-in could not be completed. Try again.';
    case 'oauth_transport':
      return 'Could not reach the GitHub sign-in service. Check your connection and try again.';
    case 'invalid_authorization_url':
      return 'The sign-in service returned an unexpected GitHub URL.';
    case 'keychain_unavailable':
    case 'keychain_verification_failed':
      return 'Could not save the GitHub token to your secure keyring.';
    case 'github_busy':
      return 'Another GitHub account change is already in progress.';
    default:
      if (error instanceof Error && error.message.trim()) return error.message.trim();
      return String(error ?? 'GitHub sign-in failed.');
  }
}

/**
 * Listens for the host-dispatched `assembly:github-oauth` CustomEvent carrying
 * `{ state, claimCode }` from an `assembly://github-oauth` deep-link callback.
 */
export function subscribeGitHubOAuthCallback(
  onCallback: (payload: GitHubOAuthCallbackPayload) => void
): () => void {
  if (typeof window === 'undefined') return () => {};
  const listener = (event: Event): void => {
    const detail = (event as CustomEvent<unknown>).detail;
    if (!detail || typeof detail !== 'object') return;
    const obj = detail as Record<string, unknown>;
    const state = typeof obj.state === 'string' ? obj.state : '';
    const claimCode =
      typeof obj.claimCode === 'string'
        ? obj.claimCode
        : typeof obj.code === 'string'
          ? obj.code
          : '';
    if (state && claimCode) {
      onCallback({ state, claimCode });
    }
  };
  window.addEventListener('assembly:github-oauth', listener);
  return () => {
    window.removeEventListener('assembly:github-oauth', listener);
  };
}

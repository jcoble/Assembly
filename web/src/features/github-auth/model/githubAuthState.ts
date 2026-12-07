/**
 * Pure GitHub Device Flow connection predicates, error mapping, and topic state reconciliation.
 * Zero external runtime imports so Node unit tests can exercise behavior directly.
 */

export const GITHUB_NOT_SIGNED_IN_CODE = 'github_not_signed_in';

export interface GitHubAccountSnapshot {
  login: string;
  hasToken: boolean;
  generation: number;
  state: string;
  error: string | null;
  pendingAttemptId?: string | null;
}

export interface ActiveGitHubOAuthAttempt {
  operationId: string;
  authorizationUrl: string;
  state: string;
  userCode: string;
  intervalSeconds: number;
}

export interface GitHubAuthViewState {
  settings: GitHubAccountSnapshot | null;
  oauthAttempt: ActiveGitHubOAuthAttempt | null;
  codeCopied: boolean;
  error: string | null;
}

const UNAUTHORIZED_MESSAGE = 'Your GitHub session expired or was revoked. Sign in again.';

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
    typeof error === 'string'
      ? error.trim()
      : error &&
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
    case 'oauth_invalid_response':
      return 'GitHub returned an unexpected sign-in response. Try again.';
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
 * Reconciles an incoming `github-settings` snapshot against the active UI Device Flow attempt so
 * completion, expiry (`oauth_expired`), denial (`oauth_denied`), transport failure, or cancel
 * always clears the waiting state and spinner.
 */
export function reconcileGitHubSettings(
  current: GitHubAuthViewState,
  next: GitHubAccountSnapshot
): GitHubAuthViewState {
  if (isGitHubConnected(next)) {
    return {
      settings: next,
      oauthAttempt: null,
      codeCopied: false,
      error: null
    };
  }

  const pendingId = next.pendingAttemptId ?? null;
  if (current.oauthAttempt) {
    if (pendingId === current.oauthAttempt.operationId) {
      return {
        settings: next,
        oauthAttempt: current.oauthAttempt,
        codeCopied: current.codeCopied,
        error: null
      };
    }

    let nextError: string | null = null;
    if (next.error) {
      nextError =
        next.state === 'unauthorized' && next.error === GITHUB_NOT_SIGNED_IN_CODE
          ? UNAUTHORIZED_MESSAGE
          : formatGitHubError(next.error);
    } else if (next.state === 'unauthorized') {
      nextError = UNAUTHORIZED_MESSAGE;
    }
    return {
      settings: next,
      oauthAttempt: null,
      codeCopied: false,
      error: nextError
    };
  }

  if (next.state === 'unauthorized') {
    const nextError =
      next.error && next.error !== GITHUB_NOT_SIGNED_IN_CODE
        ? formatGitHubError(next.error)
        : UNAUTHORIZED_MESSAGE;
    return {
      settings: next,
      oauthAttempt: null,
      codeCopied: false,
      error: nextError
    };
  }

  return {
    settings: next,
    oauthAttempt: null,
    codeCopied: false,
    error: next.error ? formatGitHubError(next.error) : null
  };
}

/**
 * Prevents a fast background completion/expiry delivered on `github-settings` before `oauthBegin`
 * returns from re-opening a finished Device Flow attempt.
 */
export function shouldActivateAttempt(
  settings: GitHubAccountSnapshot | null,
  seenAttemptIds: ReadonlySet<string>,
  attempt: ActiveGitHubOAuthAttempt
): boolean {
  if (isGitHubConnected(settings)) return false;
  if (
    seenAttemptIds.has(attempt.operationId) &&
    (settings?.pendingAttemptId ?? null) !== attempt.operationId
  ) {
    return false;
  }
  return true;
}

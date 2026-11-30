/**
 * GitHub OAuth coordinator over `.NET` `github/{oauthBegin,oauthClaim,oauthCancel}`.
 * Zero timers, zero raw Promises: `.NET`'s `GitHubOAuth` owns the 300 s attempt lifetime.
 */

import {
  beginGitHubOAuth,
  cancelGitHubOAuth,
  claimGitHubOAuth,
  type GitHubOAuthStartDto,
  type GitHubSettingsViewDto
} from '@/shared/api';
import { openExternalUrl } from '@/shared/native-host';
export {
  GITHUB_NOT_SIGNED_IN_CODE,
  formatGitHubError,
  isGitHubConnected,
  isGitHubNotSignedInError,
  subscribeGitHubOAuthCallback,
  type GitHubAccountSnapshot,
  type GitHubOAuthCallbackPayload
} from './githubAuthState';

export interface ActiveGitHubOAuthAttempt {
  operationId: string;
  authorizationUrl: string;
  state: string;
  userCode: string;
}

export function openExternalGitHubUrl(url: string): void {
  openExternalUrl(url);
}

export async function copyGitHubUserCode(code: string): Promise<boolean> {
  if (!code || typeof navigator === 'undefined' || !navigator.clipboard?.writeText) return false;
  try {
    await navigator.clipboard.writeText(code);
    return true;
  } catch {
    return false;
  }
}

export async function startGitHubOAuth(signal?: AbortSignal): Promise<ActiveGitHubOAuthAttempt> {
  const started: GitHubOAuthStartDto = await beginGitHubOAuth({ signal });
  const userCode = started.userCode || started.state;
  void copyGitHubUserCode(userCode);
  openExternalGitHubUrl(started.authorizationUrl);
  return {
    operationId: started.operationId,
    authorizationUrl: started.authorizationUrl,
    state: started.state,
    userCode
  };
}

export async function finishGitHubOAuth(
  attempt: ActiveGitHubOAuthAttempt,
  claimCode = '',
  signal?: AbortSignal
): Promise<GitHubSettingsViewDto> {
  return await claimGitHubOAuth(
    {
      operationId: attempt.operationId,
      state: attempt.state,
      claimCode: claimCode.trim()
    },
    { signal }
  );
}

export async function abortGitHubOAuth(attempt: ActiveGitHubOAuthAttempt | null): Promise<void> {
  if (!attempt) return;
  try {
    await cancelGitHubOAuth(attempt.operationId);
  } catch {
    // Ignore cancellation failures on teardown or already-expired attempts.
  }
}

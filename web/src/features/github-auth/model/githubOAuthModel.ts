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
}

export function openExternalGitHubUrl(url: string): void {
  openExternalUrl(url);
}

export async function startGitHubOAuth(signal?: AbortSignal): Promise<ActiveGitHubOAuthAttempt> {
  const started: GitHubOAuthStartDto = await beginGitHubOAuth({ signal });
  openExternalGitHubUrl(started.authorizationUrl);
  return {
    operationId: started.operationId,
    authorizationUrl: started.authorizationUrl,
    state: started.state
  };
}

export async function finishGitHubOAuth(
  attempt: ActiveGitHubOAuthAttempt,
  claimCode: string,
  signal?: AbortSignal
): Promise<GitHubSettingsViewDto> {
  const trimmed = claimCode.trim();
  if (!trimmed) {
    throw new Error('GitHub sign-in did not include a confirmation code.');
  }
  return await claimGitHubOAuth(
    {
      operationId: attempt.operationId,
      state: attempt.state,
      claimCode: trimmed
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

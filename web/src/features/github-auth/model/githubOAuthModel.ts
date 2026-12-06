/**
 * GitHub OAuth Device Flow coordinator over `.NET` `github/{oauthBegin,oauthCancel}`.
 * Zero timers, zero polling, zero raw Promises: `.NET`'s `GitHubOAuth` owns the background poller
 * and publishes completion, expiry, denial, or errors over the `github-settings` topic.
 */

import {
  beginGitHubOAuth,
  cancelGitHubOAuth,
  type GitHubOAuthStartDto
} from '@/shared/api';
import { openExternalUrl } from '@/shared/native-host';
import type { ActiveGitHubOAuthAttempt } from './githubAuthState';
export {
  GITHUB_NOT_SIGNED_IN_CODE,
  formatGitHubError,
  isGitHubConnected,
  isGitHubNotSignedInError,
  reconcileGitHubSettings,
  shouldActivateAttempt,
  type ActiveGitHubOAuthAttempt,
  type GitHubAccountSnapshot,
  type GitHubAuthViewState
} from './githubAuthState';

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

export async function startGitHubOAuth(
  signal?: AbortSignal
): Promise<{ attempt: ActiveGitHubOAuthAttempt; copied: boolean }> {
  const started: GitHubOAuthStartDto = await beginGitHubOAuth({ signal });
  const userCode = started.userCode || started.state;
  const intervalSeconds = started.intervalSeconds ?? 5;
  // Copy while Assembly still holds focus before handing off to the external browser.
  const copied = await copyGitHubUserCode(userCode);
  openExternalGitHubUrl(started.authorizationUrl);
  return {
    attempt: {
      operationId: started.operationId,
      authorizationUrl: started.authorizationUrl,
      state: started.state,
      userCode,
      intervalSeconds
    },
    copied
  };
}

export async function abortGitHubOAuth(attempt: ActiveGitHubOAuthAttempt | null): Promise<void> {
  if (!attempt) return;
  try {
    await cancelGitHubOAuth(attempt.operationId);
  } catch {
    // Ignore cancellation failures on teardown or already-expired attempts.
  }
}

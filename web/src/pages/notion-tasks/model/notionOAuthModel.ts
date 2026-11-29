/**
 * Notion OAuth coordinator over `.NET` `notion/{oauthBegin,oauthClaim,oauthCancel}`.
 * Zero timers, zero raw Promises: `.NET`'s `NotionOAuth` owns the 300 s attempt lifetime.
 */

import {
  beginNotionOAuth,
  cancelNotionOAuth,
  claimNotionOAuth,
  type NotionOAuthStartDto
} from '@/shared/api';
import { mapNotionSettings, type NotionTaskSettings } from './notionTasksModel';

export interface ActiveNotionOAuthAttempt {
  operationId: string;
  authorizationUrl: string;
  state: string;
}

export interface NotionOAuthCallbackPayload {
  state: string;
  claimCode: string;
}

export function openExternalNotionUrl(url: string): void {
  if (typeof window === 'undefined' || !url) return;
  window.open(url, '_blank', 'noopener,noreferrer');
}

export async function startNotionOAuth(signal?: AbortSignal): Promise<ActiveNotionOAuthAttempt> {
  const started: NotionOAuthStartDto = await beginNotionOAuth({ signal });
  openExternalNotionUrl(started.authorizationUrl);
  return {
    operationId: started.operationId,
    authorizationUrl: started.authorizationUrl,
    state: started.state
  };
}

export async function finishNotionOAuth(
  attempt: ActiveNotionOAuthAttempt,
  claimCode: string,
  signal?: AbortSignal
): Promise<NotionTaskSettings> {
  const trimmed = claimCode.trim();
  if (!trimmed) {
    throw new Error('Paste the claim code from the Notion authorization page.');
  }
  const view = await claimNotionOAuth(
    {
      operationId: attempt.operationId,
      state: attempt.state,
      claimCode: trimmed
    },
    { signal }
  );
  return mapNotionSettings(view);
}

export async function abortNotionOAuth(attempt: ActiveNotionOAuthAttempt | null): Promise<void> {
  if (!attempt) return;
  try {
    await cancelNotionOAuth(attempt.operationId);
  } catch {
    // Ignore cancellation failures on teardown or already-expired attempts.
  }
}

/**
 * Listens for an optional host-dispatched `assembly:notion-oauth` CustomEvent carrying
 * `{ state, claimCode }` from an `assembly://notion-oauth` deep-link callback.
 */
export function subscribeNotionOAuthCallback(
  onCallback: (payload: NotionOAuthCallbackPayload) => void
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
  window.addEventListener('assembly:notion-oauth', listener);
  return () => {
    window.removeEventListener('assembly:notion-oauth', listener);
  };
}

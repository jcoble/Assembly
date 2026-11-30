import assert from 'node:assert/strict';
import test from 'node:test';
import { SocketCallError } from '../../../shared/api/socket/socketCallError.ts';
import {
  GITHUB_NOT_SIGNED_IN_CODE,
  isGitHubConnected,
  isGitHubNotSignedInError,
  subscribeGitHubOAuthCallback,
  type GitHubOAuthCallbackPayload
} from './githubAuthState.ts';

test('isGitHubNotSignedInError detects structured github_not_signed_in errors and ignores unrelated errors', () => {
  assert.equal(
    isGitHubNotSignedInError(new SocketCallError(GITHUB_NOT_SIGNED_IN_CODE, 'Sign in to GitHub')),
    true
  );
  assert.equal(isGitHubNotSignedInError({ code: GITHUB_NOT_SIGNED_IN_CODE }), true);
  assert.equal(isGitHubNotSignedInError(new Error('Sign in to GitHub to view pull requests.')), true);
  assert.equal(isGitHubNotSignedInError(new SocketCallError('source_changed', 'Repository changed')), false);
  assert.equal(isGitHubNotSignedInError(new Error('Network timeout')), false);
});

test('isGitHubConnected requires both hasToken and connected state', () => {
  assert.equal(isGitHubConnected(null), false);
  assert.equal(
    isGitHubConnected({ login: 'octocat', hasToken: true, generation: 1, state: 'connected', error: null }),
    true
  );
  assert.equal(
    isGitHubConnected({ login: 'octocat', hasToken: true, generation: 1, state: 'unauthorized', error: 'github_not_signed_in' }),
    false
  );
  assert.equal(
    isGitHubConnected({ login: '', hasToken: false, generation: 2, state: 'unconfigured', error: null }),
    false
  );
});

test('subscribeGitHubOAuthCallback receives assembly:github-oauth CustomEvent and stops after unsubscribe', () => {
  const listeners = new Map<string, Set<(event: Event) => void>>();
  const fakeWindow = {
    addEventListener(type: string, listener: (event: Event) => void) {
      let set = listeners.get(type);
      if (!set) {
        set = new Set();
        listeners.set(type, set);
      }
      set.add(listener);
    },
    removeEventListener(type: string, listener: (event: Event) => void) {
      listeners.get(type)?.delete(listener);
    },
    dispatch(type: string, detail: unknown) {
      for (const listener of listeners.get(type) ?? []) {
        listener({ detail } as unknown as Event);
      }
    }
  };
  const previousWindow = (globalThis as { window?: unknown }).window;
  (globalThis as { window?: unknown }).window = fakeWindow;
  try {
    const received: GitHubOAuthCallbackPayload[] = [];
    const stop = subscribeGitHubOAuthCallback((payload) => received.push(payload));

    fakeWindow.dispatch('assembly:github-oauth', { state: 's1', claimCode: 'c1' });
    fakeWindow.dispatch('assembly:github-oauth', { state: 's2', code: 'c2' });
    fakeWindow.dispatch('assembly:github-oauth', { state: '', claimCode: 'c3' });
    fakeWindow.dispatch('assembly:github-oauth', null);
    assert.deepEqual(received, [
      { state: 's1', claimCode: 'c1' },
      { state: 's2', claimCode: 'c2' }
    ]);

    stop();
    fakeWindow.dispatch('assembly:github-oauth', { state: 's3', claimCode: 'c3' });
    assert.equal(received.length, 2);
  } finally {
    if (previousWindow === undefined) {
      delete (globalThis as { window?: unknown }).window;
    } else {
      (globalThis as { window?: unknown }).window = previousWindow;
    }
  }
});

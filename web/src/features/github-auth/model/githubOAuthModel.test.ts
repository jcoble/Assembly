import assert from 'node:assert/strict';
import test from 'node:test';
import { SocketCallError } from '../../../shared/api/socket/socketCallError.ts';
import {
  GITHUB_NOT_SIGNED_IN_CODE,
  formatGitHubError,
  isGitHubConnected,
  isGitHubNotSignedInError,
  reconcileGitHubSettings,
  shouldActivateAttempt,
  type ActiveGitHubOAuthAttempt,
  type GitHubAuthViewState
} from './githubAuthState.ts';

const sampleAttempt: ActiveGitHubOAuthAttempt = {
  operationId: 'op-1',
  authorizationUrl: 'https://github.com/login/device',
  state: 'WXYZ-9876',
  userCode: 'WXYZ-9876',
  intervalSeconds: 5
};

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

test('reconcileGitHubSettings preserves active device-code attempt while matching pendingAttemptId is polling', () => {
  const waiting: GitHubAuthViewState = {
    settings: null,
    oauthAttempt: sampleAttempt,
    codeCopied: true,
    error: null
  };

  const next = reconcileGitHubSettings(waiting, {
    login: '',
    hasToken: false,
    generation: 0,
    state: 'unconfigured',
    error: null,
    pendingAttemptId: 'op-1'
  });

  assert.deepEqual(next.oauthAttempt, sampleAttempt);
  assert.equal(next.codeCopied, true);
  assert.equal(next.error, null);
});

test('reconcileGitHubSettings clears spinner and waiting attempt on connected, oauth_expired, oauth_denied, transport failure, or cancel', () => {
  const waiting: GitHubAuthViewState = {
    settings: {
      login: '',
      hasToken: false,
      generation: 0,
      state: 'unconfigured',
      error: null,
      pendingAttemptId: 'op-1'
    },
    oauthAttempt: sampleAttempt,
    codeCopied: true,
    error: null
  };

  const connected = reconcileGitHubSettings(waiting, {
    login: 'jesse',
    hasToken: true,
    generation: 1,
    state: 'connected',
    error: null,
    pendingAttemptId: null
  });
  assert.equal(connected.oauthAttempt, null);
  assert.equal(connected.codeCopied, false);
  assert.equal(connected.error, null);

  const expired = reconcileGitHubSettings(waiting, {
    login: '',
    hasToken: false,
    generation: 0,
    state: 'unconfigured',
    error: 'oauth_expired',
    pendingAttemptId: null
  });
  assert.equal(expired.oauthAttempt, null);
  assert.equal(expired.codeCopied, false);
  assert.equal(expired.error, formatGitHubError('oauth_expired'));

  const denied = reconcileGitHubSettings(waiting, {
    login: '',
    hasToken: false,
    generation: 0,
    state: 'unconfigured',
    error: 'oauth_denied',
    pendingAttemptId: null
  });
  assert.equal(denied.oauthAttempt, null);
  assert.equal(denied.error, formatGitHubError('oauth_denied'));

  const transportFailed = reconcileGitHubSettings(waiting, {
    login: '',
    hasToken: false,
    generation: 0,
    state: 'unconfigured',
    error: 'oauth_transport',
    pendingAttemptId: null
  });
  assert.equal(transportFailed.oauthAttempt, null);
  assert.equal(transportFailed.error, formatGitHubError('oauth_transport'));

  const cancelled = reconcileGitHubSettings(waiting, {
    login: '',
    hasToken: false,
    generation: 0,
    state: 'unconfigured',
    error: null,
    pendingAttemptId: null
  });
  assert.equal(cancelled.oauthAttempt, null);
  assert.equal(cancelled.codeCopied, false);
  assert.equal(cancelled.error, null);
});

test('shouldActivateAttempt ignores an attempt that already completed or failed on the topic before oauthBegin returned', () => {
  const seen = new Set<string>(['op-1']);
  assert.equal(
    shouldActivateAttempt(
      { login: 'jesse', hasToken: true, generation: 1, state: 'connected', error: null, pendingAttemptId: null },
      seen,
      sampleAttempt
    ),
    false
  );
  assert.equal(
    shouldActivateAttempt(
      { login: '', hasToken: false, generation: 0, state: 'unconfigured', error: 'oauth_expired', pendingAttemptId: null },
      seen,
      sampleAttempt
    ),
    false
  );
  assert.equal(
    shouldActivateAttempt(
      { login: '', hasToken: false, generation: 0, state: 'unconfigured', error: null, pendingAttemptId: 'op-1' },
      seen,
      sampleAttempt
    ),
    true
  );
});

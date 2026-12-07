import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  defaultSignInMethodId,
  formatProviderProblem,
  parseChallengeMessage
} from './providerSignInTypes.ts';

describe('defaultSignInMethodId', () => {
  const methods = [
    { methodId: 'chat-gpt', name: 'ChatGPT', kind: 'agent' },
    { methodId: 'chat-gpt-device-code', name: 'ChatGPT (device code)', kind: 'agent' }
  ];

  it('prefers non-device sign-in locally and device sign-in on remotes', () => {
    assert.equal(defaultSignInMethodId(methods, null, false), 'chat-gpt');
    assert.equal(defaultSignInMethodId(methods, null, true), 'chat-gpt-device-code');
  });

  it('falls back to the first runnable method on remotes when no device method exists', () => {
    const terminalOnly = [
      { methodId: 'claude-ai-login', name: 'Claude Subscription', kind: 'terminal' },
      { methodId: 'console-login', name: 'Anthropic Console', kind: 'terminal' }
    ];
    assert.equal(defaultSignInMethodId(terminalOnly, null, true), 'claude-ai-login');
  });

  it('preserves an explicit valid selection regardless of preferDevice', () => {
    assert.equal(defaultSignInMethodId(methods, 'chat-gpt', true), 'chat-gpt');
  });
});

describe('parseChallengeMessage', () => {
  it('extracts a copyable one-time device code from an ACP elicitation message', () => {
    assert.deepEqual(
      parseChallengeMessage(
        'Sign in to ChatGPT and enter this code: NJB3-MP3G0',
        'https://auth.openai.com/codex/device'
      ),
      {
        text: 'Sign in to ChatGPT and enter this code: NJB3-MP3G0',
        code: 'NJB3-MP3G0'
      }
    );
  });

  it('suppresses messages that duplicate the challenge link', () => {
    assert.equal(
      parseChallengeMessage('https://example.invalid/auth', 'https://example.invalid/auth'),
      null
    );
  });

  it('keeps plain guidance text without fabricating a code', () => {
    assert.deepEqual(
      parseChallengeMessage('Open the link in your browser to continue.', 'https://example.invalid'),
      {
        text: 'Open the link in your browser to continue.',
        code: null
      }
    );
  });
});

describe('formatProviderProblem', () => {
  it('formats conflict_running:<n> without raw token leak or thread terminology', () => {
    assert.equal(
      formatProviderProblem('conflict_running:1'),
      'Stop the 1 active session on this provider before signing in again.'
    );
    assert.equal(
      formatProviderProblem('conflict_running:3'),
      'Stop the 3 active sessions on this provider before signing in again.'
    );
    assert.equal(
      formatProviderProblem('conflict_running'),
      'Stop active sessions on this provider before signing in again.'
    );
  });
});

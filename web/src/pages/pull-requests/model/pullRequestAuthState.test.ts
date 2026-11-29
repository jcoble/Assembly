import assert from 'node:assert/strict';
import test from 'node:test';
import {
  reconcilePullRequestWorkspaceAuth,
  type PullRequestWorkspaceAuthState
} from './pullRequestAuthState.ts';

interface StubPr {
  repository: string;
  number: number;
  title: string;
}

const samplePr: StubPr = {
  repository: 'jcoble/Assembly',
  number: 210,
  title: 'Native GitHub OAuth sign-in for Pull Requests'
};

test('signing out while a PR detail is open clears selected PR, link, and list for inline CTA', () => {
  const openDetail: PullRequestWorkspaceAuthState<StubPr> = {
    items: [samplePr],
    cursor: 'cursor-1',
    totalCount: 1,
    error: 'stale detail error',
    needsGitHubSignIn: false,
    loaded: true,
    selected: samplePr,
    link: { repository: samplePr.repository, number: samplePr.number }
  };

  const { next, reload } = reconcilePullRequestWorkspaceAuth(openDetail, {
    connected: false,
    state: 'unconfigured'
  });

  assert.equal(reload, false);
  assert.equal(next.needsGitHubSignIn, true);
  assert.equal(next.selected, null);
  assert.equal(next.link, null);
  assert.deepEqual(next.items, []);
  assert.equal(next.cursor, null);
  assert.equal(next.totalCount, 0);
  assert.equal(next.error, null);
});

test('token revocation (unauthorized) while viewing PR detail clears selected PR even before list loaded', () => {
  const deepLinkedDetail: PullRequestWorkspaceAuthState<StubPr> = {
    items: [],
    cursor: null,
    totalCount: 0,
    error: null,
    needsGitHubSignIn: false,
    loaded: false,
    selected: samplePr,
    link: { repository: samplePr.repository, number: samplePr.number }
  };

  const { next, reload } = reconcilePullRequestWorkspaceAuth(deepLinkedDetail, {
    connected: false,
    state: 'unauthorized'
  });

  assert.equal(reload, false);
  assert.equal(next.needsGitHubSignIn, true);
  assert.equal(next.selected, null);
  assert.equal(next.link, null);
});

test('connecting GitHub while showing sign-in CTA clears CTA and triggers PR reload', () => {
  const waitingForSignIn: PullRequestWorkspaceAuthState<StubPr> = {
    items: [],
    cursor: null,
    totalCount: 0,
    error: null,
    needsGitHubSignIn: true,
    loaded: true,
    selected: null,
    link: null
  };

  const { next, reload } = reconcilePullRequestWorkspaceAuth(waitingForSignIn, {
    connected: true,
    state: 'connected'
  });

  assert.equal(reload, true);
  assert.equal(next.needsGitHubSignIn, false);
});

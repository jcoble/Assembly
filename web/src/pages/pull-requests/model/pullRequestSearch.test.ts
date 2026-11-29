import assert from 'node:assert/strict';
import test from 'node:test';
import {
  dotnetPullRequestQuery,
  dotnetPullRequestState,
  githubRepositorySlug
} from './pullRequestSearch.ts';

test('dotnetPullRequestState maps all PR filter states and open scopes without gaps', () => {
  assert.equal(dotnetPullRequestState('open', 'everyone'), 'open');
  assert.equal(dotnetPullRequestState('open', 'mine'), 'mine');
  assert.equal(dotnetPullRequestState('open', 'needs-review'), 'review');
  assert.equal(dotnetPullRequestState('merged', 'everyone'), 'merged');
  assert.equal(dotnetPullRequestState('merged', 'mine'), 'merged');
  assert.equal(dotnetPullRequestState('closed', 'needs-review'), 'closed');
  assert.equal(dotnetPullRequestState('all', 'everyone'), 'all');
});

test('dotnetPullRequestQuery preserves scope across merged/closed/all and searches PR numbers across all states', () => {
  assert.deepEqual(dotnetPullRequestQuery('open', 'mine', ''), {
    state: 'mine',
    search: 'sort:updated-desc'
  });
  assert.deepEqual(dotnetPullRequestQuery('merged', 'mine', 'auth'), {
    state: 'merged',
    search: 'author:@me (auth OR head:auth OR author:auth) sort:updated-desc'
  });
  assert.deepEqual(dotnetPullRequestQuery('closed', 'needs-review', '"exact phrase" label:bug'), {
    state: 'closed',
    search: 'review-requested:@me "exact phrase" label:bug sort:updated-desc'
  });
  assert.deepEqual(dotnetPullRequestQuery('open', 'mine', '#204'), {
    state: 'all',
    search: '204 sort:updated-desc'
  });
  assert.deepEqual(dotnetPullRequestQuery('closed', 'everyone', '42'), {
    state: 'all',
    search: '42 sort:updated-desc'
  });
});

test('githubRepositorySlug extracts owner/repo from github.com repoKeys only', () => {
  assert.equal(githubRepositorySlug('github.com/jcoble/Assembly.git'), 'jcoble/Assembly');
  assert.equal(githubRepositorySlug('github.com/jcoble/Assembly/'), 'jcoble/Assembly');
  assert.equal(githubRepositorySlug('gitlab.com/jcoble/Assembly'), null);
  assert.equal(githubRepositorySlug(null), null);
});

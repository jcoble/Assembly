import assert from 'node:assert/strict';
import test from 'node:test';
import {
  ACTIVE_REMOTE_TARGET_FILTER,
  dotnetPullRequestQuery,
  dotnetPullRequestState,
  githubRepositorySlug,
  resolvePullRequestOwnerProject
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

test('resolvePullRequestOwnerProject keeps "All local projects" on the local owner when active target is remote', () => {
  const localProject = {
    id: 'proj-local',
    machine: 'local',
    rootPath: '/Users/jesse/dev/Assembly',
    slug: 'jcoble/Assembly'
  };
  const remoteProject = {
    id: 'proj-remote',
    machine: 'workbox-test',
    rootPath: '/home/blackcolours/dev/Assembly',
    slug: 'jcoble/Assembly'
  };
  const remoteTarget = { machine: 'workbox-test', projectId: remoteProject.id };

  // Choosing "All local projects" (projectFilter === '') must resolve the local owner,
  // never the active remote target sharing the same repository slug.
  assert.deepEqual(
    resolvePullRequestOwnerProject({
      repository: 'jcoble/Assembly',
      projectFilter: '',
      projects: [remoteProject, localProject],
      target: remoteTarget
    }),
    { id: 'proj-local', machine: 'local', rootPath: '/Users/jesse/dev/Assembly' }
  );

  // Explicitly selecting the remote project resolves the remote owner.
  assert.deepEqual(
    resolvePullRequestOwnerProject({
      repository: 'jcoble/Assembly',
      projectFilter: remoteProject.id,
      projects: [remoteProject, localProject],
      target: remoteTarget
    }),
    { id: 'proj-remote', machine: 'workbox-test', rootPath: '/home/blackcolours/dev/Assembly' }
  );

  // Explicitly selecting a project with a different slug refuses to cross over to another machine.
  assert.equal(
    resolvePullRequestOwnerProject({
      repository: 'jcoble/OtherRepo',
      projectFilter: remoteProject.id,
      projects: [remoteProject, localProject],
      target: remoteTarget
    }),
    null
  );

  // Active remote target sentinel returns null so detail/file calls route through the session target.
  assert.equal(
    resolvePullRequestOwnerProject({
      repository: 'jcoble/Assembly',
      projectFilter: ACTIVE_REMOTE_TARGET_FILTER,
      projects: [remoteProject, localProject],
      target: remoteTarget
    }),
    null
  );

  // When no local GitHub projects exist at all, "All local projects" falls back to the remote target.
  assert.deepEqual(
    resolvePullRequestOwnerProject({
      repository: 'jcoble/Assembly',
      projectFilter: '',
      projects: [remoteProject],
      target: remoteTarget
    }),
    { id: 'proj-remote', machine: 'workbox-test', rootPath: '/home/blackcolours/dev/Assembly' }
  );
});

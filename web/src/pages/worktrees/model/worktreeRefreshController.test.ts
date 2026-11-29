import assert from 'node:assert/strict';
import test from 'node:test';
import type { ProjectWorktree, WorktreeRepositorySummary } from './worktreeRecord.ts';
import { createWorktreeRefreshController } from './worktreeRefreshController.ts';

function makeTestAbortScope() {
  let controller = new AbortController();
  let disposed = false;
  return {
    get signal() {
      return controller.signal;
    },
    next() {
      controller.abort();
      controller = new AbortController();
      if (disposed) controller.abort();
      return controller.signal;
    },
    dispose() {
      disposed = true;
      controller.abort();
    }
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function sampleWorktree(path: string, branch: string): ProjectWorktree {
  return {
    repo: 'Assembly',
    path,
    branch,
    taskID: null,
    isMain: branch === 'main',
    isDirty: false,
    hasUnmergedCommits: false,
    lastActivity: null,
    deleteEligibility: ''
  };
}

test('createWorktreeRefreshController aborts prior read on target switch and discards stale response', async () => {
  const firstRead = deferred<ProjectWorktree[] | null>();
  const secondRead = deferred<ProjectWorktree[] | null>();
  const signals: AbortSignal[] = [];

  const controller = createWorktreeRefreshController({
    createScope: makeTestAbortScope,
    remoteUnlinkedMessage: 'unlinked',
    fetchWorktrees: (target, _repo, signal) => {
      signals.push(signal);
      return target.kind === 'session' && target.sessionId === 's1'
        ? firstRead.promise
        : secondRead.promise;
    },
    fetchSummaries: async () => []
  });

  const p1 = controller.run({
    target: { kind: 'session', machine: 'local', sessionId: 's1', projectId: null, checkoutRoot: '/repo1' },
    root: '/repo1',
    repoName: 'repo1'
  });
  const p2 = controller.run({
    target: { kind: 'session', machine: 'local', sessionId: 's2', projectId: null, checkoutRoot: '/repo2' },
    root: '/repo2',
    repoName: 'repo2'
  });

  assert.equal(signals[0].aborted, true);
  assert.equal(signals[1].aborted, false);

  secondRead.resolve([sampleWorktree('/repo2', 'main')]);
  firstRead.resolve([sampleWorktree('/repo1', 'main')]);

  const [r1, r2] = await Promise.all([p1, p2]);
  assert.deepEqual(r1, { status: 'aborted' });
  assert.equal(r2.status, 'ok');
  if (r2.status === 'ok') {
    assert.equal(r2.worktrees[0].path, '/repo2');
  }
});

test('createWorktreeRefreshController cancels pending git status summary on dispose', async () => {
  const summaryGate = deferred<WorktreeRepositorySummary[]>();
  let summarySignal: AbortSignal | null = null;

  const controller = createWorktreeRefreshController({
    createScope: makeTestAbortScope,
    remoteUnlinkedMessage: 'unlinked',
    fetchWorktrees: async () => [sampleWorktree('/repo', 'main')],
    fetchSummaries: (_target, _root, signal) => {
      summarySignal = signal;
      return summaryGate.promise;
    }
  });

  const pending = controller.run({
    target: { kind: 'session', machine: 'local', sessionId: 's1', projectId: null, checkoutRoot: '/repo' },
    root: '/repo',
    repoName: 'repo'
  });

  await Promise.resolve();
  assert.ok(summarySignal);
  assert.equal((summarySignal as AbortSignal).aborted, false);

  controller.dispose();
  assert.equal((summarySignal as AbortSignal).aborted, true);

  summaryGate.resolve([{ path: '/repo', ahead: 1, behind: 0, hasUpstream: true, error: null }]);
  assert.deepEqual(await pending, { status: 'aborted' });
});

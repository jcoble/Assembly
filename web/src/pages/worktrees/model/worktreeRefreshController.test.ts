import assert from 'node:assert/strict';
import test from 'node:test';
import type { ProjectWorktree, WorktreeRepositorySummary } from './worktreeRecord.ts';
import {
  createWorktreeActivator,
  createWorktreeRefreshController
} from './worktreeRefreshController.ts';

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

test('createWorktreeActivator skips backend refresh on session-state-only updates while refreshing on target/root/reset', () => {
  type Input = {
    target: { kind: 'session'; machine: string; sessionId: string; projectId: string | null; checkoutRoot: string | null } | null;
    root: string | null;
    sessions: { ownedId: string; state: 'live' | 'background' | 'exited' }[];
  };

  let activated = false;
  let latestSessions: Input['sessions'] = [];
  let refreshCount = 0;

  const activator = createWorktreeActivator<Input>({
    isActivated: () => activated,
    targetKey: (target) =>
      target.kind === 'session'
        ? `session/${target.machine}/${target.sessionId}/${target.checkoutRoot ?? '-'}`
        : `folder-view/${target.machine}/${target.projectId}/${target.folder}`,
    applyInput: (input) => {
      activated = true;
      latestSessions = input.sessions;
    },
    refresh: () => {
      refreshCount += 1;
    }
  });

  const targetA = {
    kind: 'session' as const,
    machine: 'local',
    sessionId: 's1',
    projectId: 'p1',
    checkoutRoot: '/repo'
  };

  assert.equal(
    activator.activate({ target: targetA, root: '/repo', sessions: [{ ownedId: 's1', state: 'live' }] }),
    true
  );
  assert.equal(refreshCount, 1);
  assert.equal(latestSessions[0]?.state, 'live');

  // Same target & root, rail session state flips — updates store reactively, does NOT re-fetch.
  assert.equal(
    activator.activate({
      target: { ...targetA },
      root: '/repo',
      sessions: [
        { ownedId: 's1', state: 'exited' },
        { ownedId: 's2', state: 'live' }
      ]
    }),
    false
  );
  assert.equal(refreshCount, 1);
  assert.equal(latestSessions.length, 2);
  assert.equal(latestSessions[0]?.state, 'exited');

  // Changing root refreshes.
  assert.equal(
    activator.activate({ target: targetA, root: '/repo-wt', sessions: latestSessions }),
    true
  );
  assert.equal(refreshCount, 2);

  // Changing target refreshes.
  assert.equal(
    activator.activate({
      target: { ...targetA, sessionId: 's2' },
      root: '/repo-wt',
      sessions: latestSessions
    }),
    true
  );
  assert.equal(refreshCount, 3);

  // Resetting (panel unmount/remount) refreshes again for the same target & root.
  activator.reset();
  assert.equal(
    activator.activate({
      target: { ...targetA, sessionId: 's2' },
      root: '/repo-wt',
      sessions: latestSessions
    }),
    true
  );
  assert.equal(refreshCount, 4);
});

test('createWorktreeActivator cancels in-flight load on disconnect and restarts read for the same target on reconnect', async () => {
  type Input = {
    target: { kind: 'session'; machine: string; sessionId: string; projectId: string | null; checkoutRoot: string | null } | null;
    root: string | null;
    connected: boolean;
  };

  const firstRead = deferred<ProjectWorktree[] | null>();
  const secondRead = deferred<ProjectWorktree[] | null>();
  let fetchCalls = 0;

  const controller = createWorktreeRefreshController({
    createScope: makeTestAbortScope,
    remoteUnlinkedMessage: 'unlinked',
    fetchWorktrees: () => {
      fetchCalls += 1;
      return fetchCalls === 1 ? firstRead.promise : secondRead.promise;
    },
    fetchSummaries: async () => []
  });

  let activated = false;
  let loading = false;
  let requestId = 0;
  let loadedWorktrees: ProjectWorktree[] = [];
  let pendingRun: Promise<void> | null = null;

  const target = {
    kind: 'session' as const,
    machine: 'local',
    sessionId: 's1',
    projectId: 'p1',
    checkoutRoot: '/repo'
  };

  const runRefresh = async (ticket: number) => {
    const outcome = await controller.run({ target, root: '/repo', repoName: 'repo' });
    if (requestId !== ticket) return;
    if (outcome.status === 'aborted') {
      loading = false;
      return;
    }
    if (outcome.status === 'ok') {
      loadedWorktrees = outcome.worktrees;
      loading = false;
    }
  };

  const startRefresh = () => {
    requestId += 1;
    loading = true;
    pendingRun = runRefresh(requestId);
  };

  const activator = createWorktreeActivator<Input>({
    isActivated: () => activated,
    targetKey: (t) =>
      t.kind === 'session'
        ? `session/${t.machine}/${t.sessionId}/${t.checkoutRoot ?? '-'}`
        : `folder-view/${t.machine}/${t.projectId}/${t.folder}`,
    applyInput: () => {
      activated = true;
    },
    refresh: startRefresh,
    cancel: () => {
      controller.cancel();
      loading = false;
    }
  });

  // 1. Initial connect starts read #1 (still in-flight -> loading is true).
  assert.equal(activator.activate({ target, root: '/repo', connected: true }), true);
  assert.equal(fetchCalls, 1);
  assert.equal(loading, true);

  // 2. Transport aborts read #1 on disconnect (before status flips): loading clears immediately.
  firstRead.reject(new DOMException('WebSocket connection closed', 'AbortError'));
  await pendingRun;
  assert.equal(loading, false);

  // 3. Connection status reports disconnected: loadedKey invalidates without restarting while offline.
  assert.equal(activator.activate({ target, root: '/repo', connected: false }), false);
  assert.equal(fetchCalls, 1);
  assert.equal(loading, false);

  // 4. WebSocket reconnects for the exact same (target, root): restarts read #2 and completes cleanly.
  assert.equal(activator.activate({ target, root: '/repo', connected: true }), true);
  assert.equal(fetchCalls, 2);
  assert.equal(loading, true);
  secondRead.resolve([sampleWorktree('/repo', 'main')]);
  await pendingRun;
  assert.equal(loading, false);
  assert.equal(loadedWorktrees.length, 1);
  assert.equal(loadedWorktrees[0].path, '/repo');
});

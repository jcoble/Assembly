import assert from 'node:assert/strict';
import test from 'node:test';
import {
  createExpectedSourceCache,
  isSourceChangedError,
  type ExpectedSourceRecord
} from './expectedSourceCache.ts';

test('expectedSourceCache returns local engine ExpectedSource when requireLocal is true and null for local sessions', async () => {
  let localCalls = 0;
  let localMachine: string | null = 'local-mac';
  const cache = createExpectedSourceCache({
    getLocalMachine: () => localMachine,
    async resolveLocal() {
      localCalls += 1;
      return { machine: 'resolved-local', generation: 0, routeMachine: null };
    },
    async resolveRemote(routeMachine) {
      return { machine: `engine-${routeMachine}`, generation: 1, routeMachine };
    }
  });

  assert.equal(await cache.resolveForMachine('local'), null);
  assert.equal(await cache.resolveForMachine(null), null);
  assert.deepEqual(await cache.resolveForMachine('local', { requireLocal: true }), {
    machine: 'local-mac',
    generation: 0,
    routeMachine: null
  });
  assert.equal(localCalls, 0);

  localMachine = null;
  assert.deepEqual(await cache.resolveForMachine('local', { requireLocal: true }), {
    machine: 'resolved-local',
    generation: 0,
    routeMachine: null
  });
  assert.equal(localCalls, 1);
});

test('expectedSourceCache invalidates stale remote generation on source_changed and rejects stale in-flight writes', async () => {
  let generation = 1;
  const pending: { resolve: ((value: ExpectedSourceRecord) => void) | null } = { resolve: null };

  const cache = createExpectedSourceCache({
    getLocalMachine: () => 'local-mac',
    async resolveLocal() {
      return { machine: 'local-mac', generation: 0, routeMachine: null };
    },
    async resolveRemote(routeMachine) {
      if (generation === 2 && !pending.resolve) {
        return await new Promise<ExpectedSourceRecord>((resolve) => {
          pending.resolve = resolve;
        });
      }
      return { machine: 'remote-engine', generation, routeMachine };
    }
  });

  const first = await cache.resolveForMachine('workbox');
  assert.equal(first?.generation, 1);

  generation = 2;
  // Still cached until invalidated.
  const cached = await cache.resolveForMachine('workbox');
  assert.equal(cached?.generation, 1);

  // Non-source_changed error leaves cache intact.
  assert.equal(cache.invalidateIfStale({ code: 'failed', message: 'boom' }, 'workbox'), false);
  assert.equal((await cache.resolveForMachine('workbox'))?.generation, 1);

  // source_changed evicts the stale generation so the next resolve fetches fresh generation.
  assert.equal(
    isSourceChangedError(Object.assign(new Error('changed'), { code: 'source_changed' })),
    true
  );
  assert.equal(cache.invalidateIfStale({ code: 'source_changed' }, 'workbox'), true);

  // Start a slow resolve for gen 2, invalidate while it is in flight, then advance to gen 3.
  const inFlight = cache.resolveForMachine('workbox');
  cache.clear('workbox');
  generation = 3;
  pending.resolve?.({ machine: 'remote-engine', generation: 2, routeMachine: 'workbox' });
  await inFlight;

  // Stale gen 2 response must NOT have repopulated the cache; next read gets gen 3.
  const fresh = await cache.resolveForMachine('workbox');
  assert.equal(fresh?.generation, 3);
});

test('expectedSourceCache coalesces concurrent remote resolves and only aborts underlying RPC when all waiters abort', async () => {
  let remoteCalls = 0;
  let underlyingAborted = false;
  const pending: { settle: ((value: ExpectedSourceRecord) => void) | null } = { settle: null };

  const cache = createExpectedSourceCache({
    getLocalMachine: () => 'local-mac',
    async resolveLocal() {
      return { machine: 'local-mac', generation: 0, routeMachine: null };
    },
    async resolveRemote(routeMachine, signal) {
      remoteCalls += 1;
      return await new Promise<ExpectedSourceRecord>((resolve, reject) => {
        if (signal?.aborted) {
          underlyingAborted = true;
          reject(new DOMException('aborted', 'AbortError'));
          return;
        }
        signal?.addEventListener(
          'abort',
          () => {
            underlyingAborted = true;
            reject(new DOMException('aborted', 'AbortError'));
          },
          { once: true }
        );
        pending.settle = (value) => resolve({ ...value, routeMachine });
      });
    }
  });

  // Three concurrent callers (e.g. git/status, git/history, git/prs) share ONE resolveRemote call.
  const c1 = new AbortController();
  const c2 = new AbortController();
  const c3 = new AbortController();
  const p1 = cache.resolveForMachine('workbox-test', { signal: c1.signal });
  const p2 = cache.resolveForMachine('workbox-test', { signal: c2.signal });
  const p3 = cache.resolveForMachine('workbox-test', { signal: c3.signal });

  assert.equal(remoteCalls, 1);

  // Aborting one waiter does NOT abort the shared RPC while other waiters remain.
  c1.abort();
  assert.equal(underlyingAborted, false);

  pending.settle?.({ machine: 'wb-engine', generation: 7, routeMachine: 'workbox-test' });
  await assert.rejects(p1, { name: 'AbortError' });
  const [r2, r3] = await Promise.all([p2, p3]);
  assert.deepEqual(r2, { machine: 'wb-engine', generation: 7, routeMachine: 'workbox-test' });
  assert.deepEqual(r3, { machine: 'wb-engine', generation: 7, routeMachine: 'workbox-test' });

  // When ALL waiters abort on a fresh resolve, the underlying RPC is cancelled immediately.
  cache.clear('workbox-test');
  const c4 = new AbortController();
  const c5 = new AbortController();
  const p4 = cache.resolveForMachine('workbox-test', { signal: c4.signal });
  const p5 = cache.resolveForMachine('workbox-test', { signal: c5.signal });
  assert.equal(remoteCalls, 2);
  c4.abort();
  assert.equal(underlyingAborted, false);
  c5.abort();
  assert.equal(underlyingAborted, true);
  await assert.rejects(p4, { name: 'AbortError' });
  await assert.rejects(p5, { name: 'AbortError' });
});

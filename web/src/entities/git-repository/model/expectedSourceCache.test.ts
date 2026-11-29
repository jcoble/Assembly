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

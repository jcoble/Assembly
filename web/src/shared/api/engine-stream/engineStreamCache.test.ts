import assert from 'node:assert/strict';
import test from 'node:test';
import { EngineStreamCache, type EngineTransport } from './engineStreamCache.ts';
import type { EngineStreamFrame, EngineSubscribeOptions, EngineSubscriptionHandle } from '../socket/socketFrames.ts';

test('EngineStreamCache drains concurrent event bursts strictly in arrival order and aborts cleanly on dispose', async () => {
  const listenerRef: { current: ((frame: EngineStreamFrame) => void) | null } = { current: null };
  const acks: number[] = [];
  let unsubscribed = false;

  const resolvers: Array<() => void> = [];
  const appliedOrder: number[] = [];

  const transport: EngineTransport = {
    subscribeEngine(_opts: EngineSubscribeOptions, listener: (frame: EngineStreamFrame) => void): EngineSubscriptionHandle {
      listenerRef.current = listener;
      return {
        ack(through: number) {
          acks.push(through);
        },
        next() {},
        resubscribe() {},
        unsubscribe() {
          unsubscribed = true;
          listenerRef.current = null;
        }
      };
    },
    fetchEntitiesPage(args, signal) {
      const id = args.refs[0]?.id ?? '';
      const version = id === 'r1' ? appliedOrder.length + 2 : 1;
      return new Promise((resolve, reject) => {
        if (signal.aborted) {
          reject(new Error('aborted'));
          return;
        }
        resolvers.push(() => {
          appliedOrder.push(version);
          resolve({
            items: [{ entityKind: 'run', id: 'r1', version, machine: 'mac', title: `v${version}` }],
            next: null
          });
        });
      });
    },
    bulkGeneration: () => 1
  };

  const cache = new EngineStreamCache(transport);
  const scope = { machine: 'mac', topic: 'runs' as const, key: null };
  const stop = cache.watch(scope, () => {});

  listenerRef.current?.({
    type: 'snapshot',
    machine: 'mac',
    through: 1,
    at: { kind: 'run', id: 'r1', version: 1 },
    more: false,
    items: [{ entityKind: 'run', id: 'r1', version: 1, machine: 'mac', title: 'v1' }]
  });

  // Burst two events before the first fetch completes; the second must not start until the first finishes.
  listenerRef.current?.({
    type: 'events',
    machine: 'mac',
    after: 1,
    through: 2,
    more: false,
    at: { kind: 'run', id: 'r1', version: 2 },
    rows: null,
    events: [{ machine: 'mac', seq: 2, entityKind: 'run', entityId: 'r1', version: 2 }]
  });
  listenerRef.current?.({
    type: 'events',
    machine: 'mac',
    after: 2,
    through: 3,
    more: false,
    at: { kind: 'run', id: 'r1', version: 3 },
    rows: null,
    events: [{ machine: 'mac', seq: 3, entityKind: 'run', entityId: 'r1', version: 3 }]
  });

  assert.equal(resolvers.length, 1, 'second event must wait for first event fetch to finish');
  resolvers.shift()?.();
  await new Promise((r) => setTimeout(r, 0));

  assert.equal(resolvers.length, 1, 'second event starts only after first commits');
  resolvers.shift()?.();
  await new Promise((r) => setTimeout(r, 0));

  assert.deepEqual(acks, [1, 2, 3]);
  assert.equal(cache.getItems(scope)[0]?.version, 3);

  stop();
  assert.equal(unsubscribed, true);
  assert.deepEqual(cache.getItems(scope), []);
});

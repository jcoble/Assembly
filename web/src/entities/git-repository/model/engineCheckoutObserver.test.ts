import assert from 'node:assert/strict';
import test from 'node:test';
import { createEngineCheckoutObserver } from './engineCheckoutObserver.ts';

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
}

test('events frame with rows:null triggers engine/entity refresh and resolves refused checkout cleanly', async () => {
  let fetchCalls = 0;
  let refusedReason: string | null = null;
  let readyCalls = 0;

  const observer = createEngineCheckoutObserver({
    sessionId: 'sess-ag',
    getOperationId: () => 'op-105',
    async fetchEntity() {
      fetchCalls += 1;
      return {
        id: 'sess-ag',
        checkoutOperationId: 'op-105',
        checkoutState: 'refused',
        checkoutReason: 'unsupported_resume'
      };
    },
    onReady() {
      readyCalls += 1;
    },
    onRefused(reason) {
      refusedReason = reason;
    },
    onStreamError(msg) {
      assert.fail(`unexpected stream error: ${msg}`);
    }
  });

  observer.handleFrame({
    type: 'events',
    machine: 'local',
    after: 10,
    through: 11,
    events: [
      {
        machine: 'local',
        seq: 11,
        entityKind: 'session',
        entityId: 'sess-ag',
        version: 4,
        kind: 'session.checkout_refused'
      }
    ],
    more: false,
    rows: null,
    at: { kind: 'session', id: 'sess-ag', version: 4 }
  });

  await flushMicrotasks();

  assert.equal(fetchCalls, 1);
  assert.equal(readyCalls, 0);
  assert.equal(refusedReason, 'unsupported_resume');
});

function createDeferred<T>(): { promise: Promise<T>; resolve: (value: T) => void } {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

test('overlapping events frames with rows:null coalesce into non-overlapping entity refreshes and catch mid-flight refusal', async () => {
  let inFlight = 0;
  let maxConcurrent = 0;
  let fetchCount = 0;
  const firstFetch = createDeferred<Record<string, unknown> | null>();
  let refusedReason: string | null = null;

  const observer = createEngineCheckoutObserver({
    sessionId: 'sess-ag',
    getOperationId: () => 'op-200',
    async fetchEntity() {
      fetchCount += 1;
      inFlight += 1;
      maxConcurrent = Math.max(maxConcurrent, inFlight);
      if (fetchCount === 1) {
        const result = await firstFetch.promise;
        inFlight -= 1;
        return result;
      }
      inFlight -= 1;
      return {
        id: 'sess-ag',
        checkoutOperationId: 'op-200',
        checkoutState: 'refused',
        checkoutReason: 'checkout_conflict'
      };
    },
    onReady() {
      assert.fail('expected refusal');
    },
    onRefused(reason) {
      refusedReason = reason;
    },
    onStreamError(msg) {
      assert.fail(`unexpected stream error: ${msg}`);
    }
  });

  const baseEventsFrame = {
    type: 'events' as const,
    machine: 'local',
    after: 1,
    through: 2,
    events: [
      {
        machine: 'local',
        seq: 2,
        entityKind: 'session',
        entityId: 'sess-ag',
        version: 2
      }
    ],
    more: false,
    rows: null,
    at: null
  };

  // First event starts first entity fetch (still pending).
  observer.handleFrame(baseEventsFrame);
  // Second & third events arrive while first fetch is still in flight.
  observer.handleFrame({ ...baseEventsFrame, through: 3 });
  observer.handleFrame({ ...baseEventsFrame, through: 4 });

  assert.equal(fetchCount, 1);
  assert.equal(maxConcurrent, 1);

  // First fetch returns pending -> queued second fetch runs immediately and resolves refusal.
  firstFetch.resolve({
    id: 'sess-ag',
    checkoutOperationId: 'op-200',
    checkoutState: 'pending'
  });

  await flushMicrotasks();

  assert.equal(fetchCount, 2);
  assert.equal(maxConcurrent, 1);
  assert.equal(refusedReason, 'checkout_conflict');
});

test('events frame with rows:null resolves ready when entity confirms checkout', async () => {
  let readyCalls = 0;

  const observer = createEngineCheckoutObserver({
    sessionId: 'sess-1',
    getOperationId: () => 'op-ok',
    async fetchEntity() {
      return {
        id: 'sess-1',
        checkoutOperationId: 'op-ok',
        checkoutState: 'ready'
      };
    },
    onReady() {
      readyCalls += 1;
    },
    onRefused(reason) {
      assert.fail(`unexpected refusal: ${reason}`);
    },
    onStreamError(msg) {
      assert.fail(`unexpected stream error: ${msg}`);
    }
  });

  observer.handleFrame({
    type: 'events',
    machine: 'local',
    after: 1,
    through: 2,
    events: [],
    more: false,
    rows: null,
    at: { kind: 'session', id: 'sess-1', version: 5 }
  });

  await flushMicrotasks();
  assert.equal(readyCalls, 1);
});

test('dispose suppresses late callbacks from an in-flight entity refresh', async () => {
  const pendingFetch = createDeferred<Record<string, unknown> | null>();
  let called = false;

  const observer = createEngineCheckoutObserver({
    sessionId: 'sess-1',
    getOperationId: () => 'op-cancel',
    fetchEntity() {
      return pendingFetch.promise;
    },
    onReady() {
      called = true;
    },
    onRefused() {
      called = true;
    },
    onStreamError() {
      called = true;
    }
  });

  observer.handleFrame({
    type: 'events',
    machine: 'local',
    after: 1,
    through: 2,
    events: [{ machine: 'local', seq: 2, entityKind: 'session', entityId: 'sess-1', version: 2 }],
    more: false,
    rows: null,
    at: null
  });

  observer.dispose();
  pendingFetch.resolve({
    id: 'sess-1',
    checkoutOperationId: 'op-cancel',
    checkoutState: 'refused',
    checkoutReason: 'unsupported_resume'
  });

  await flushMicrotasks();
  assert.equal(called, false);
});

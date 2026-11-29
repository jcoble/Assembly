import assert from 'node:assert/strict';
import test from 'node:test';
import { BuildBoardAnswerQueue, type BuildBoardAnswerTarget } from './buildBoardAnswerQueue.ts';

interface FakeQuestion extends BuildBoardAnswerTarget {
  key: string;
  asked_at_ms: number;
}

test('BuildBoardAnswerQueue deduplicates concurrent answers, preserves retry payload on failure, and isolates re-asked generations', async () => {
  const calls: Array<{ key: string; text: string; dismiss: boolean }> = [];
  const gate: { release: (() => void) | null } = { release: null };
  let shouldFail = false;

  const queue = new BuildBoardAnswerQueue<FakeQuestion>(async (_machine, q, text, opts) => {
    calls.push({ key: `${q.key}:${q.asked_at_ms}`, text, dismiss: Boolean(opts.dismiss) });
    if (gate.release === null && calls.length === 1) {
      await new Promise<void>((resolve) => {
        gate.release = resolve;
      });
    }
    if (shouldFail) throw new Error('network down');
  });

  const q1: FakeQuestion = { key: 'TSK-1:q1', asked_at_ms: 1000 };
  const ctrl = new AbortController();
  const stateKey = 'local:TSK-1:q1:1000';

  const first = queue.answer('local', q1, 'ship it', ctrl.signal);
  assert.equal(queue.stateOf(stateKey).busy, true);

  // Concurrent click on the exact same question must be dropped instead of double-submitting.
  const duplicate = await queue.answer('local', q1, 'ship it twice', ctrl.signal);
  assert.equal(duplicate, false);
  assert.equal(calls.length, 1);

  gate.release?.();
  assert.equal(await first, true);
  assert.equal(queue.stateOf(stateKey).busy, false);

  // Failed submission records unrecorded retry text; aborted submission does not poison retry state.
  shouldFail = true;
  const q2: FakeQuestion = { key: 'TSK-2:q2', asked_at_ms: 2000 };
  await assert.rejects(() => queue.answer('local', q2, 'use option A', ctrl.signal), /network down/);
  assert.equal(queue.stateOf('local:TSK-2:q2:2000').unrecorded, 'use option A');

  // A re-asked question with a newer asked_at_ms must NOT inherit the prior failed retry payload.
  const q2Reasked: FakeQuestion = { key: 'TSK-2:q2', asked_at_ms: 3000 };
  assert.equal(queue.stateOf('local:TSK-2:q2:3000').unrecorded, undefined);

  // Aborted failure must not store a stale retry payload.
  const aborted = new AbortController();
  aborted.abort();
  await assert.rejects(() => queue.answer('local', q2Reasked, 'ignored', aborted.signal), /network down/);
  assert.equal(queue.stateOf('local:TSK-2:q2:3000').unrecorded, undefined);

  // Retrying q2 succeeds and clears unrecorded state.
  shouldFail = false;
  assert.equal(await queue.answer('local', q2, 'different text', ctrl.signal), true);
  assert.equal(calls.at(-1)?.text, 'use option A');
  assert.equal(queue.stateOf('local:TSK-2:q2:2000').unrecorded, undefined);
});

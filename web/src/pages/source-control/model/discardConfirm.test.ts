import assert from 'node:assert/strict';
import test from 'node:test';
import {
  canRequestDiscard,
  describeDiscardQuestion,
  reconcilePendingDiscard
} from './discardConfirm.ts';

test('canRequestDiscard blocks discard requests when Source Control is hidden or covered by Settings', () => {
  assert.equal(canRequestDiscard({ visible: false, canChange: true, busy: false }), false);
  assert.equal(canRequestDiscard({ visible: true, canChange: false, busy: false }), false);
  assert.equal(canRequestDiscard({ visible: true, canChange: true, busy: true }), false);
  assert.equal(canRequestDiscard({ visible: true, canChange: true, busy: false }), true);
});

test('reconcilePendingDiscard clears any open discard confirmation when Source Control becomes hidden', () => {
  const pending = {
    question: describeDiscardQuestion({
      scope: 'file',
      targets: [{ relativePath: 'src/tooltip.tsx', untracked: false }]
    })
  };

  assert.equal(reconcilePendingDiscard(pending, true), pending);
  assert.equal(reconcilePendingDiscard(pending, false), null);
  assert.equal(reconcilePendingDiscard(null, false), null);
});

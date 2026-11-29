import assert from 'node:assert/strict';
import test from 'node:test';
import { createSessionOverrideInvalidator } from './sessionOverrideInvalidator.ts';

test('session-switch invalidator clears inspected folder override independently of picker mount', () => {
  let overrideFolder: string | null = '/work/harbor-api';
  let clearCalls = 0;

  const invalidator = createSessionOverrideInvalidator('sess-lumen', () => {
    overrideFolder = null;
    clearCalls += 1;
  });

  // Staying on the same session preserves the inspected project override.
  assert.equal(invalidator.sync('sess-lumen'), false);
  assert.equal(overrideFolder, '/work/harbor-api');
  assert.equal(clearCalls, 0);

  // Switching to another session (even while OtherProjectPicker is unmounted on Terminal/Worktrees)
  // immediately clears the inspected folder override.
  assert.equal(invalidator.sync('sess-tideline'), true);
  assert.equal(overrideFolder, null);
  assert.equal(clearCalls, 1);

  // Picking another project on the new session and switching away clears it again.
  overrideFolder = '/work/other-repo';
  assert.equal(invalidator.sync('sess-tideline'), false);
  assert.equal(overrideFolder, '/work/other-repo');

  assert.equal(invalidator.sync(null), true);
  assert.equal(overrideFolder, null);
  assert.equal(clearCalls, 2);
});

import assert from 'node:assert/strict';
import test from 'node:test';
import type { WorkbenchTarget } from '@/shared/routing';
import { resolveHostFileTarget } from './resolveHostFileTarget.ts';

test('resolveHostFileTarget merges GPUI checkoutRoot when mirrored remote session has null checkoutRoot', () => {
  const inspected: WorkbenchTarget = {
    kind: 'session',
    machine: 'workbox-test',
    sessionId: 'rem-verify-01',
    projectId: 'proj-remote',
    checkoutRoot: null
  };

  const resolved = resolveHostFileTarget(
    {
      sessionId: 'rem-verify-01',
      machine: 'workbox-test',
      checkoutRoot: '/tmp/remote-repo',
      folderViewId: null
    },
    inspected,
    null
  );

  assert.deepEqual(resolved, {
    kind: 'session',
    machine: 'workbox-test',
    sessionId: 'rem-verify-01',
    projectId: 'proj-remote',
    checkoutRoot: '/tmp/remote-repo'
  });
});

test('resolveHostFileTarget keeps inspected session identity when checkoutRoot is already known', () => {
  const inspected: WorkbenchTarget = {
    kind: 'session',
    machine: 'local',
    sessionId: 'sess-local',
    projectId: 'proj-local',
    checkoutRoot: '/work/local-repo'
  };

  const resolved = resolveHostFileTarget(
    {
      sessionId: 'sess-local',
      machine: 'local',
      checkoutRoot: '/work/local-repo',
      folderViewId: null
    },
    inspected,
    null
  );

  assert.equal(resolved, inspected);
});

test('resolveHostFileTarget decodes folderViewId into a folder-view target', () => {
  const resolved = resolveHostFileTarget(
    {
      sessionId: null,
      machine: 'workbox-test',
      checkoutRoot: '/tmp/a',
      folderViewId: 'view:70726f6a2d31:2f746d702f61'
    },
    null,
    null
  );

  assert.deepEqual(resolved, {
    kind: 'folder-view',
    machine: 'workbox-test',
    projectId: 'proj-1',
    folder: '/tmp/a'
  });
});

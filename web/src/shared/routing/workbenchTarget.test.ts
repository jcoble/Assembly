import assert from 'node:assert/strict';
import test from 'node:test';
import {
  folderViewId,
  workbenchTargetKey,
  workbenchTargetSessionField,
  workbenchTargetWorkspaceKey
} from './workbenchTarget.ts';

test('folderViewId matches .NET FolderView.Id lowercase UTF-8 hex encoding byte-for-byte', () => {
  // "proj-1" -> 70726f6a2d31, "/tmp/a" -> 2f746d702f61
  assert.equal(folderViewId('proj-1', '/tmp/a'), 'view:70726f6a2d31:2f746d702f61');
  // Multi-byte UTF-8 ("café") -> 636166c3a9
  assert.equal(folderViewId('p', 'café'), 'view:70:636166c3a9');
});

test('workbenchTargetKey distinguishes checkouts/worktrees on the same session and folder views', () => {
  const mainCheckout = {
    kind: 'session' as const,
    machine: 'mac',
    sessionId: 's1',
    projectId: 'p1',
    checkoutRoot: '/repo'
  };
  const worktreeCheckout = {
    kind: 'session' as const,
    machine: 'mac',
    sessionId: 's1',
    projectId: 'p1',
    checkoutRoot: '/repo-wt'
  };
  const folderView = {
    kind: 'folder-view' as const,
    machine: 'mac',
    projectId: 'p1',
    folder: '/repo'
  };

  assert.notEqual(workbenchTargetKey(mainCheckout), workbenchTargetKey(worktreeCheckout));
  assert.equal(workbenchTargetSessionField(mainCheckout), 's1');
  assert.equal(workbenchTargetSessionField(folderView), folderViewId('p1', '/repo'));
  assert.deepEqual(workbenchTargetWorkspaceKey(mainCheckout), {
    machine: 'mac',
    sessionId: 's1',
    checkoutRoot: '/repo'
  });
  assert.equal(workbenchTargetWorkspaceKey(folderView), null);
});

import assert from 'node:assert/strict';
import test from 'node:test';
import type { WorkbenchTarget } from '@/shared/routing';
import {
  activeKeyAfterClose,
  clearPendingOpenFileOperations,
  closeOpenFile,
  editorFileKey,
  findOpenFile,
  needsRead,
  patchOpenFile,
  unlockOpenFile,
  upsertOpenFile,
  type OpenEditorFile
} from './codeEditorStoreOps.ts';
import type { SourceRecord } from './codeEditorTypes.ts';

const LUMEN_TARGET: WorkbenchTarget = {
  kind: 'session',
  machine: 'local',
  sessionId: 'sess-lumen',
  projectId: 'proj-lumen',
  checkoutRoot: '/work/lumen-ui'
};

const HARBOR_TARGET: WorkbenchTarget = {
  kind: 'folder-view',
  machine: 'local',
  projectId: 'proj-harbor',
  folder: '/work/harbor-api'
};

const LUMEN_KEY = 'session:local:sess-lumen:/work/lumen-ui';
const HARBOR_KEY = 'folder:local:/work/harbor-api';

function makeRecord(root: string, relativePath: string, language: SourceRecord['language']): SourceRecord {
  const fileName = relativePath.split('/').pop() ?? relativePath;
  return {
    path: `${root}/${relativePath}`,
    relativePath,
    fileName,
    language,
    byteCount: 0
  };
}

test('clean last-tab close disposes buffer so reopening requires a fresh read', () => {
  const record = makeRecord('/work/lumen-ui', 'src/tokens.ts', 'typescript');
  const tabId = `code-editor:${LUMEN_KEY}:src/tokens.ts`;

  let files: OpenEditorFile[] = upsertOpenFile([], record, {
    target: LUMEN_TARGET,
    targetKey: LUMEN_KEY,
    tabId
  });
  const opened = findOpenFile(files, 'src/tokens.ts', LUMEN_KEY, tabId);
  assert.ok(opened);
  assert.equal(needsRead(opened), true);

  files = patchOpenFile(files, opened.key, {
    preview: {
      ...record,
      content: 'export const version = 1;\n',
      byteCount: 26,
      lineCount: 1,
      revision: 'rev-1'
    },
    draftContent: 'export const version = 1;\n',
    baseRevision: 'rev-1',
    dirty: false,
    loading: false
  });
  const loaded = findOpenFile(files, opened.key);
  assert.ok(loaded);
  assert.equal(needsRead(loaded), false);

  // Close the clean last tab by relativePath + target + tabId (same shape as WorkbenchTopBar).
  const nextActive = activeKeyAfterClose(files, loaded.key, loaded.key);
  files = closeOpenFile(files, 'src/tokens.ts', LUMEN_KEY, tabId);
  assert.equal(files.length, 0);
  assert.equal(nextActive, null);

  // Reopen the same file after an external disk edit: must start empty and require a fresh read.
  files = upsertOpenFile(files, record, {
    target: LUMEN_TARGET,
    targetKey: LUMEN_KEY,
    tabId
  });
  const reopened = findOpenFile(files, 'src/tokens.ts', LUMEN_KEY, tabId);
  assert.ok(reopened);
  assert.equal(reopened.preview, null);
  assert.equal(reopened.baseRevision, null);
  assert.equal(reopened.draftContent, null);
  assert.equal(needsRead(reopened), true);
});

test('identical relativePath across different projects stays isolated by target key', () => {
  const lumenReadme = makeRecord('/work/lumen-ui', 'README.md', 'markdown');
  const harborReadme = makeRecord('/work/harbor-api', 'README.md', 'markdown');
  const lumenTabId = `code-editor:${LUMEN_KEY}:README.md`;
  const harborTabId = `code-editor:${HARBOR_KEY}:README.md`;

  let files: OpenEditorFile[] = upsertOpenFile([], lumenReadme, {
    target: LUMEN_TARGET,
    targetKey: LUMEN_KEY,
    tabId: lumenTabId
  });
  files = upsertOpenFile(files, harborReadme, {
    target: HARBOR_TARGET,
    targetKey: HARBOR_KEY,
    tabId: harborTabId
  });

  assert.equal(files.length, 2);
  assert.notEqual(files[0].key, files[1].key);
  assert.equal(files[0].key, editorFileKey(LUMEN_KEY, '/work/lumen-ui/README.md'));
  assert.equal(files[1].key, editorFileKey(HARBOR_KEY, '/work/harbor-api/README.md'));

  // Scoped lookup finds the exact project's buffer; bare untargeted relativePath never collides.
  const foundLumen = findOpenFile(files, 'README.md', LUMEN_KEY);
  const foundHarbor = findOpenFile(files, 'README.md', HARBOR_KEY);
  assert.equal(foundLumen?.path, '/work/lumen-ui/README.md');
  assert.equal(foundHarbor?.path, '/work/harbor-api/README.md');
  assert.equal(findOpenFile(files, 'README.md'), null);

  // Populating and dirtying Lumen UI README does not touch Harbor API README.
  files = patchOpenFile(files, foundLumen!.key, {
    preview: {
      ...lumenReadme,
      content: '# Lumen UI\n',
      byteCount: 11,
      lineCount: 1,
      revision: 'rev-lumen'
    },
    draftContent: '# Lumen UI (edited)\n',
    baseRevision: 'rev-lumen',
    dirty: true
  });
  files = patchOpenFile(files, foundHarbor!.key, {
    preview: {
      ...harborReadme,
      content: '# Harbor API\n',
      byteCount: 13,
      lineCount: 1,
      revision: 'rev-harbor'
    },
    draftContent: '# Harbor API\n',
    baseRevision: 'rev-harbor',
    dirty: false
  });

  assert.equal(findOpenFile(files, 'README.md', LUMEN_KEY)?.dirty, true);
  assert.equal(findOpenFile(files, 'README.md', HARBOR_KEY)?.dirty, false);
  assert.equal(findOpenFile(files, 'README.md', HARBOR_KEY)?.preview?.content, '# Harbor API\n');

  // Closing Harbor API README leaves Lumen UI README open and dirty.
  files = closeOpenFile(files, 'README.md', HARBOR_KEY, harborTabId);
  assert.equal(files.length, 1);
  assert.equal(findOpenFile(files, 'README.md', HARBOR_KEY), null);
  const remaining = findOpenFile(files, 'README.md', LUMEN_KEY);
  assert.equal(remaining?.path, '/work/lumen-ui/README.md');
  assert.equal(remaining?.dirty, true);
});

test('editor unmount teardown clears pending loading and saving flags so remount can retry IO', () => {
  const pendingReadRecord = makeRecord('/work/lumen-ui', 'src/tokens.ts', 'typescript');
  const pendingSaveRecord = makeRecord('/work/lumen-ui', 'src/button.tsx', 'tsx');
  const readTabId = `code-editor:${LUMEN_KEY}:src/tokens.ts`;
  const saveTabId = `code-editor:${LUMEN_KEY}:src/button.tsx`;

  let files: OpenEditorFile[] = upsertOpenFile([], pendingReadRecord, {
    target: LUMEN_TARGET,
    targetKey: LUMEN_KEY,
    tabId: readTabId
  });
  files = upsertOpenFile(files, pendingSaveRecord, {
    target: LUMEN_TARGET,
    targetKey: LUMEN_KEY,
    tabId: saveTabId
  });

  const readKey = editorFileKey(LUMEN_KEY, pendingReadRecord.path);
  const saveKey = editorFileKey(LUMEN_KEY, pendingSaveRecord.path);

  // Simulate an in-flight initial read on tokens.ts and an in-flight save on button.tsx.
  files = patchOpenFile(files, readKey, { loading: true });
  files = patchOpenFile(files, saveKey, {
    preview: {
      ...pendingSaveRecord,
      content: 'export const Button = () => null;\n',
      byteCount: 34,
      lineCount: 1,
      revision: 'rev-btn-1'
    },
    draftContent: 'export const Button = () => "ok";\n',
    baseRevision: 'rev-btn-1',
    dirty: true,
    saving: true
  });

  assert.equal(needsRead(findOpenFile(files, readKey)!), false);
  assert.equal(findOpenFile(files, saveKey)?.saving, true);

  // Switching to a non-editor tab unmounts EditorPanel, cancels IO, and clears pending flags.
  files = clearPendingOpenFileOperations(files);

  const afterRead = findOpenFile(files, readKey)!;
  const afterSave = findOpenFile(files, saveKey)!;
  assert.equal(afterRead.loading, false);
  assert.equal(needsRead(afterRead), true);
  assert.equal(afterSave.saving, false);
  assert.equal(afterSave.dirty, true);
  assert.equal(afterSave.draftContent, 'export const Button = () => "ok";\n');
});

test('outside-session read-only state and explicit unlock persist across editor remounts', () => {
  const harborReadme = makeRecord('/work/harbor-api', 'README.md', 'markdown');
  const harborTabId = `code-editor:${HARBOR_KEY}:README.md`;
  const harborFileKey = editorFileKey(HARBOR_KEY, harborReadme.path);

  // Open an outside-session file read-only and load its preview.
  let files: OpenEditorFile[] = upsertOpenFile([], harborReadme, {
    target: HARBOR_TARGET,
    targetKey: HARBOR_KEY,
    tabId: harborTabId,
    readOnlyReason: '/work/harbor-api'
  });
  files = patchOpenFile(files, harborFileKey, {
    preview: {
      ...harborReadme,
      content: '# Harbor API\n',
      byteCount: 13,
      lineCount: 1,
      revision: 'rev-1'
    },
    draftContent: null,
    dirty: false,
    loading: false
  });

  // Remounting EditorPanel (e.g. after visiting Git Changes) re-runs openTargetFile while preview exists:
  // readOnlyReason must remain set because the user never clicked "Edit anyway".
  files = upsertOpenFile(files, harborReadme, {
    target: HARBOR_TARGET,
    targetKey: HARBOR_KEY,
    tabId: harborTabId,
    readOnlyReason: '/work/harbor-api'
  });
  const afterRemount = findOpenFile(files, harborFileKey)!;
  assert.equal(afterRemount.readOnlyReason, '/work/harbor-api');
  assert.equal(afterRemount.readOnlyUnlocked, false);

  // Explicitly clicking "Edit anyway" unlocks the buffer and survives subsequent remounts.
  files = unlockOpenFile(files, harborFileKey);
  files = upsertOpenFile(files, harborReadme, {
    target: HARBOR_TARGET,
    targetKey: HARBOR_KEY,
    tabId: harborTabId,
    readOnlyReason: '/work/harbor-api'
  });
  const afterUnlockRemount = findOpenFile(files, harborFileKey)!;
  assert.equal(afterUnlockRemount.readOnlyReason, null);
  assert.equal(afterUnlockRemount.readOnlyUnlocked, true);

  // Closing and reopening fresh starts read-only again.
  files = closeOpenFile(files, 'README.md', HARBOR_KEY, harborTabId);
  files = upsertOpenFile(files, harborReadme, {
    target: HARBOR_TARGET,
    targetKey: HARBOR_KEY,
    tabId: harborTabId,
    readOnlyReason: '/work/harbor-api'
  });
  const reopened = findOpenFile(files, harborFileKey)!;
  assert.equal(reopened.readOnlyReason, '/work/harbor-api');
  assert.equal(reopened.readOnlyUnlocked, false);
});

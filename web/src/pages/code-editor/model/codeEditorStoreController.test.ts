import assert from 'node:assert/strict';
import test from 'node:test';
import type { WorkbenchTarget } from '@/shared/routing';
import {
  createCodeEditorStoreController,
  createInitialCodeEditorStoreState,
  type CodeEditorStoreState
} from './codeEditorStoreController.ts';
import { needsRead } from './codeEditorStoreOps.ts';
import type { SourceRecord } from './codeEditorTypes.ts';

interface SvelteClientRuntime {
  proxy<T>(value: T): T;
  effect_root(fn: () => void): () => void;
  user_effect(fn: () => void | (() => void)): void;
  flush(): void;
}

const SVELTE_CLIENT_SPECIFIER = 'svelte/internal/client';
const svelteClient = (await import(SVELTE_CLIENT_SPECIFIER)) as SvelteClientRuntime;

const TARGET: WorkbenchTarget = {
  kind: 'session',
  machine: 'local',
  sessionId: 'sess-verify',
  projectId: 'proj-verify',
  checkoutRoot: '/work/verify-sample'
};
const TARGET_KEY = 'session/local/sess-verify//work/verify-sample';

function makeRecord(relativePath: string, language: SourceRecord['language']): SourceRecord {
  const fileName = relativePath.split('/').pop() ?? relativePath;
  return {
    path: `/work/verify-sample/${relativePath}`,
    relativePath,
    fileName,
    language,
    byteCount: 0
  };
}

function makeController() {
  const state = svelteClient.proxy<CodeEditorStoreState>(createInitialCodeEditorStoreState());
  const controller = createCodeEditorStoreController({
    state,
    targetKeyOf: (target) => (target ? TARGET_KEY : null),
    recordFromPath: (_root, path) => makeRecord(path.split('/').pop() ?? path, 'csharp')
  });
  return { state, controller };
}

test('discarding the sole dirty editor tab in the same flush as panel unmount does not resurrect the draft on immediate reopen', () => {
  const { state, controller } = makeController();
  const host = svelteClient.proxy({ panelMounted: true });
  const programRecord = makeRecord('Program.cs', 'csharp');
  const tabId = `code-editor:${TARGET_KEY}:Program.cs`;

  // Simulate EditorPanel's onMount teardown running clearPendingCodeEditorOperations()
  // during the same Svelte 5 reactive flush that closes and unmounts the sole editor tab.
  const disposeRoot = svelteClient.effect_root(() => {
    svelteClient.user_effect(() => {
      if (!host.panelMounted) return;
      return () => {
        controller.clearPendingCodeEditorOperations();
      };
    });
  });

  try {
    svelteClient.flush();

    const opened = controller.openCodeEditorFile(programRecord, {
      target: TARGET,
      targetKey: TARGET_KEY,
      tabId
    });
    const cleanSource = 'namespace VerifySample;\npublic static class Program { public static void Main() {} }\n';
    controller.setCodeEditorFilePreview(opened.key, {
      ...programRecord,
      content: cleanSource,
      byteCount: cleanSource.length,
      lineCount: 2,
      revision: 'rev-1'
    });
    controller.setCodeEditorFileDraft(opened.key, `${cleanSource}var bad = Greeter.MissingSym;\n`);
    svelteClient.flush();

    assert.equal(state.openFiles.length, 1);
    assert.equal(controller.isCodeEditorPathDirty('Program.cs', TARGET, tabId), true);

    // Same synchronous handler as EditorPanel.confirmCloseDiscard():
    // dispose buffer + close sole tab (unmounting EditorPanel in the same Svelte flush).
    let disposedCount = 0;
    const unsubscribeDispose = controller.registerCodeEditorDisposeHook(() => {
      disposedCount += 1;
    });
    controller.disposeCodeEditorTab(opened.key);
    host.panelMounted = false;
    svelteClient.flush();
    unsubscribeDispose();

    assert.equal(disposedCount, 1);
    assert.equal(state.openFiles.length, 0, 'teardown must not resurrect the discarded file from Svelte old_values');
    assert.equal(state.activeKey, null);
    assert.equal(controller.isCodeEditorPathDirty('Program.cs', TARGET, tabId), false);

    // Immediately reopen Program.cs: must start clean and require a fresh disk read.
    host.panelMounted = true;
    svelteClient.flush();
    const reopened = controller.openCodeEditorFile(programRecord, {
      target: TARGET,
      targetKey: TARGET_KEY,
      tabId
    });
    svelteClient.flush();

    assert.equal(reopened.dirty, false);
    assert.equal(reopened.preview, null);
    assert.equal(reopened.draftContent, null);
    assert.equal(needsRead(reopened), true);
  } finally {
    disposeRoot();
  }
});

test('panel unmount in the same flush as discarding a tab clears pending IO on retained tabs without resurrecting the closed tab', () => {
  const { state, controller } = makeController();
  const host = svelteClient.proxy({ panelMounted: true });
  const programRecord = makeRecord('Program.cs', 'csharp');
  const readmeRecord = makeRecord('README.md', 'markdown');

  const disposeRoot = svelteClient.effect_root(() => {
    svelteClient.user_effect(() => {
      if (!host.panelMounted) return;
      return () => {
        controller.clearPendingCodeEditorOperations();
      };
    });
  });

  try {
    svelteClient.flush();

    const program = controller.openCodeEditorFile(programRecord, {
      target: TARGET,
      targetKey: TARGET_KEY,
      tabId: `code-editor:${TARGET_KEY}:Program.cs`
    });
    const readme = controller.openCodeEditorFile(readmeRecord, {
      target: TARGET,
      targetKey: TARGET_KEY,
      tabId: `code-editor:${TARGET_KEY}:README.md`
    });
    controller.setCodeEditorFilePreview(program.key, {
      ...programRecord,
      content: 'class A {}\n',
      byteCount: 11,
      lineCount: 1,
      revision: 'rev-1'
    });
    controller.setCodeEditorFileDraft(program.key, 'class Broken {\n');
    controller.markCodeEditorFileLoading(readme.key);
    svelteClient.flush();

    // Discard Program.cs and switch to a non-editor tab (unmounting EditorPanel in the same flush).
    controller.disposeCodeEditorTab(program.key);
    host.panelMounted = false;
    svelteClient.flush();

    assert.equal(state.openFiles.length, 1, 'discarded tab must stay removed while retained tab remains');
    assert.equal(state.openFiles[0].key, readme.key);
    assert.equal(state.openFiles[0].loading, false, 'pending read flag on retained tab must be cleared on unmount');
    assert.equal(needsRead(state.openFiles[0]), true);

    // Also verify closing a sole loading tab in the same flush as unmount never resurrects it.
    host.panelMounted = true;
    svelteClient.flush();
    controller.markCodeEditorFileLoading(readme.key);
    svelteClient.flush();

    controller.disposeCodeEditorTab(readme.key);
    host.panelMounted = false;
    svelteClient.flush();

    assert.equal(state.openFiles.length, 0, 'closing a loading sole tab must not resurrect it on unmount');
  } finally {
    disposeRoot();
  }
});

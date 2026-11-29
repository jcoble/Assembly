<script lang="ts">
  /**
   * Secondary-pane page adapter for the Code Editor (`pages/code-editor/`).
   * Bridges `workbenchNavigationStore` secondary tabs (`kind === 'code-editor'`)
   * with `EditorPanel.svelte`, ensuring closed tabs dispose their CodeMirror state.
   */
  import { untrack } from 'svelte';

  import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
  import {
    workbenchNavigationStore,
    workbenchTargetKey,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { codeEditorState } from '../model/codeEditorStore.svelte';
  import EditorPanel from './EditorPanel.svelte';

  interface Props {
    target?: WorkbenchTarget | null;
    path?: string | null;
    line?: number | null;
    tabId?: string | null;
  }

  let { target = null, path = null, line = null, tabId = null }: Props = $props();

  let editorPanel = $state<{
    openTargetFile(args: {
      target: WorkbenchTarget | null;
      path: string;
      line?: number | null;
    }): boolean;
    disposeClosedPath(path: string, discard?: boolean): void;
  } | null>(null);

  const effectiveTarget = $derived(target ?? sessionInspectedTargetStore.target);
  const effectiveRoot = $derived(
    effectiveTarget
      ? effectiveTarget.kind === 'folder-view'
        ? effectiveTarget.folder
        : (effectiveTarget.checkoutRoot ?? '')
      : ''
  );
  const sessionRoot = $derived(
    sessionSelectionStore.selected?.checkoutRoot ?? sessionSelectionStore.selected?.root ?? ''
  );

  let lastOpenedKey = '';

  $effect(() => {
    const activePath = path;
    const activeLine = line;
    const activeTarget = effectiveTarget;
    const activeTabId = tabId;
    const panel = editorPanel;
    if (!panel || !activePath) return;
    const key = `${activeTabId ?? ''}\0${activeTarget ? workbenchTargetKey(activeTarget) : ''}\0${activePath}\0${activeLine ?? ''}`;
    if (key === lastOpenedKey) return;
    lastOpenedKey = key;
    untrack(() => {
      panel.openTargetFile({ target: activeTarget, path: activePath, line: activeLine });
    });
  });

  // Dispose closed code-editor tabs cleanly when they are removed from the top tab bar.
  $effect(() => {
    const openEditorTabPaths = new Set(
      workbenchNavigationStore.secondaryTabs
        .filter((tab) => tab.kind === 'code-editor' && tab.payload?.path)
        .map((tab) => tab.payload!.path!)
    );
    const panel = editorPanel;
    if (!panel) return;
    untrack(() => {
      for (const file of [...codeEditorState.openFiles]) {
        if (
          !openEditorTabPaths.has(file.path) &&
          !openEditorTabPaths.has(file.relativePath)
        ) {
          panel.disposeClosedPath(file.path, false);
        }
      }
    });
  });

  function closeEditorTab(id: string): void {
    workbenchNavigationStore.closeSecondaryTab(id);
  }

  function closeAllEditorTabs(): void {
    const ids = workbenchNavigationStore.secondaryTabs
      .filter((tab) => tab.kind === 'code-editor')
      .map((tab) => tab.id);
    for (const id of ids) {
      workbenchNavigationStore.closeSecondaryTab(id);
    }
  }
</script>

<EditorPanel
  bind:this={editorPanel}
  target={effectiveTarget}
  {sessionRoot}
  showing={true}
  rootAvailable={Boolean(effectiveRoot)}
  onCloseTab={closeEditorTab}
  onCloseAllEditorTabs={closeAllEditorTabs}
/>

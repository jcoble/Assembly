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
    type SecondaryTab,
    type WorkbenchTarget
  } from '@/shared/routing';
  import {
    codeEditorState,
    disposeCodeEditorTab,
    type OpenEditorFile
  } from '../model/codeEditorStore.svelte';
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
      tabId?: string | null;
    }): boolean;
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

  function tabMatchesOpenFile(tab: SecondaryTab, file: OpenEditorFile): boolean {
    if (tab.kind !== 'code-editor' || !tab.payload?.path) return false;
    if (file.tabId && tab.id === file.tabId) return true;
    const tabTargetKey = tab.payload.target ? workbenchTargetKey(tab.payload.target) : null;
    if (tabTargetKey !== null && file.targetKey !== tabTargetKey) return false;
    return tab.payload.path === file.path || tab.payload.path === file.relativePath;
  }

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
      panel.openTargetFile({
        target: activeTarget,
        path: activePath,
        line: activeLine,
        tabId: activeTabId
      });
    });
  });

  // Defense-in-depth disposal when an editor tab is removed outside WorkbenchTopBar.closeTab.
  $effect(() => {
    const editorTabs = workbenchNavigationStore.secondaryTabs.filter(
      (tab) => tab.kind === 'code-editor' && tab.payload?.path
    );
    if (!editorPanel) return;
    untrack(() => {
      for (const file of [...codeEditorState.openFiles]) {
        if (!editorTabs.some((tab) => tabMatchesOpenFile(tab, file))) {
          disposeCodeEditorTab(file.key);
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

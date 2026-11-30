<script lang="ts">
  /**
   * FilesPanel.svelte — lazy file explorer over `.NET` `files/*` WebSocket RPCs.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/FilesPanel.svelte`.
   */
  import { onDestroy, untrack } from 'svelte';

  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import {
    workbenchNavigationStore,
    workbenchSignalsStore,
    workbenchTargetKey,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { Input } from '@/shared/ui/input';

  import {
    applySessionCheckoutFromFiles,
    fetchExplorerCheckouts,
    revealExplorerPathInFileManager,
    type ExplorerCheckoutOption
  } from '../api/fileExplorerSocket';
  import {
    commitExplorerEntry,
    pasteExplorerClipboard,
    trashExplorerItem,
    type PendingFileEntry
  } from '../model/fileExplorerFileOps';
  import {
    buildFilesContextMenuItems,
    buildFilesScopeOptions,
    mapSearchMatchesToTreeItems
  } from '../model/fileExplorerMenu';
  import { createFileExplorerSearchStore } from '../model/fileExplorerSearchStore.svelte';
  import {
    activateFileExplorer,
    loadExplorerDirectory,
    refreshFileExplorer,
    revealExplorerPath,
    scanExplorerRoot,
    stopFileExplorerScan,
    unloadExplorerDirectory
  } from '../model/fileExplorerService';
  import {
    canonicalExplorerPath,
    consumeFileExplorerFilterFocus,
    explorerFullPath,
    explorerRelativeDir,
    fileExplorerNodes,
    fileExplorerState,
    loadedExplorerDirectoryDepth,
    selectExplorerPath,
    setExplorerIncludeExcluded
  } from '../model/fileExplorerStore.svelte';
  import {
    FILE_TREE_OVERSCAN_ROWS,
    FILE_TREE_ROW_HEIGHT,
    explorerFolderLabel,
    fileHistoryTarget,
    visibleFileTreeNodes,
    windowFileTreeNodes
  } from '../model/fileExplorerTreeModel';
  import { watchExplorerFileTree } from '../model/fileExplorerWatch';
  import FileHistoryPane from './FileHistoryPane.svelte';
  import FilesPanelEmptyStates from './FilesPanelEmptyStates.svelte';
  import FilesPanelHeader from './FilesPanelHeader.svelte';
  import FilesPanelTree, {
    type FilesClipboardEntry,
    type FilesTreeItem
  } from './FilesPanelTree.svelte';

  interface Props {
    visible: boolean;
    target: WorkbenchTarget | null;
    readOnlyReason?: string | null;
    viewing?: boolean;
    filterFocusRequest?: number;
  }

  let { visible, target, readOnlyReason = null, viewing = false, filterFocusRequest = 0 }: Props = $props();

  const READ_ONLY_SCOPE_MESSAGE = 'This folder is open for reading only — switch back to the session folder to change it.';
  const MUTATING_ACTIONS = new Set(['new-file', 'new-folder', 'cut', 'paste', 'rename', 'delete']);

  let filterInput = $state<HTMLInputElement | null>(null);
  $effect(() => {
    void filterFocusRequest;
    const pendingFocus = fileExplorerState.filterFocusPending;
    const input = filterInput;
    if (!visible || !input || !pendingFocus) return;
    untrack(() => consumeFileExplorerFilterFocus());
    input.focus();
    input.select();
  });

  let inspectedCheckout = $state('');
  let checkouts = $state<ExplorerCheckoutOption[]>([]);
  let expanded = $state.raw<Set<string>>(new Set());
  let treeData = $state.raw<FilesTreeItem[]>([]);
  let sortDirection = $state<'ascending' | 'descending'>('ascending');
  let pending = $state<PendingFileEntry | null>(null);
  let pendingName = $state('');
  let entryField = $state<HTMLInputElement | null>(null);
  let actionError = $state<string | null>(null);
  let fileClipboard = $state.raw<FilesClipboardEntry | null>(null);
  let contextMenuNode = $state.raw<FilesTreeItem | null>(null);
  let treeScroll = $state<HTMLDivElement | null>(null);
  let treeScrollTop = $state(0);
  let treeHeight = $state(400);
  let virtualized = $state(true);
  let searchText = $state('');
  const fileSearch = createFileExplorerSearchStore();
  let scopePickerOpen = $state(false);
  let fileHistoryOpen = $state(false);
  let checkoutBusy = $state(false);

  const ownerScope = createAbortScope();
  const actionScope = createAbortScope();
  const watchScope = createAbortScope();
  let scopedTargetKey = '';
  let lastSignalRevision = untrack(() => workbenchSignalsStore.fileTreeRevision);
  let revealGeneration = 0;

  const baseRoot = $derived(
    target ? (target.kind === 'session' ? (target.checkoutRoot ?? '') : target.folder).trim() : ''
  );
  const effectiveTarget = $derived.by((): WorkbenchTarget | null => {
    if (!target) return null;
    if (
      inspectedCheckout &&
      canonicalExplorerPath(inspectedCheckout) !== canonicalExplorerPath(baseRoot) &&
      target.projectId
    ) {
      return {
        kind: 'folder-view',
        machine: target.machine,
        projectId: target.projectId,
        folder: inspectedCheckout
      };
    }
    return target;
  });
  const effectiveTargetKey = $derived(effectiveTarget ? workbenchTargetKey(effectiveTarget) : '');
  const projectRoot = $derived(
    canonicalExplorerPath(fileExplorerState.root || inspectedCheckout || baseRoot)
  );
  const readOnlyInspection = $derived(
    Boolean(readOnlyReason) ||
      (Boolean(inspectedCheckout) &&
        canonicalExplorerPath(inspectedCheckout) !== canonicalExplorerPath(baseRoot))
  );
  const loadedNodes = $derived(fileExplorerNodes());
  const listed = $derived(fileExplorerState.lastScanFinishedAt !== null);
  const searching = $derived(searchText.trim().length > 0);
  const treeVisible = $derived(
    fileExplorerState.activated && fileExplorerState.unavailable === null && loadedNodes.length > 0
  );
  const rootListed = $derived.by(() => {
    void loadedNodes.length;
    return fileExplorerState.root !== null && loadedExplorerDirectoryDepth(fileExplorerState.root) !== null;
  });

  const scopeOptions = $derived(buildFilesScopeOptions(baseRoot, checkouts, viewing));
  const scopeValue = $derived(projectRoot || canonicalExplorerPath(baseRoot));
  const scopeLabel = $derived.by(() => {
    const option = scopeOptions.find(
      (candidate) => canonicalExplorerPath(candidate.path) === canonicalExplorerPath(scopeValue)
    );
    if (!option) return explorerFolderLabel(scopeValue) || 'Session folder';
    return canonicalExplorerPath(option.path) === canonicalExplorerPath(baseRoot)
      ? explorerFolderLabel(option.path)
      : option.label;
  });

  const searchTreeData = $derived(
    mapSearchMatchesToTreeItems(fileSearch.state.matches, projectRoot, fileExplorerState.selectedPath)
  );
  const displayedTreeData = $derived(searching ? searchTreeData : treeData);
  const visibleRows = $derived(
    visibleFileTreeNodes(displayedTreeData, expanded, compareTreeNodes)
  );
  const treeWindow = $derived(
    windowFileTreeNodes(
      visibleRows,
      treeScrollTop,
      treeHeight,
      FILE_TREE_ROW_HEIGHT,
      FILE_TREE_OVERSCAN_ROWS
    )
  );
  const renderedRows = $derived(virtualized ? treeWindow.nodes : visibleRows);

  const activeEditorPath = $derived.by(() => {
    const tab = workbenchNavigationStore.activeSecondaryTab;
    return tab?.kind === 'code-editor' && tab.payload?.path ? tab.payload.path : null;
  });
  let historyPath = $state<string | null>(null);
  $effect(() => {
    historyPath =
      fileExplorerState.selectedPath ??
      (activeEditorPath ? explorerFullPath(projectRoot, activeEditorPath) : null);
  });
  const selectedFile = $derived(fileHistoryTarget(projectRoot, historyPath, loadedNodes));

  const canMutate = (): boolean => Boolean(effectiveTarget) && !readOnlyInspection;
  const mutationReason = (): string => readOnlyReason || READ_ONLY_SCOPE_MESSAGE;
  const describeError = (err: unknown): string => (err instanceof Error ? err.message : String(err));

  function compareTreeNodes(left: FilesTreeItem, right: FilesTreeItem): number {
    if (left.isDirectory !== right.isDirectory) return left.isDirectory ? -1 : 1;
    const order = left.name.localeCompare(right.name, undefined, { numeric: true, sensitivity: 'base' });
    return sortDirection === 'ascending' ? order : -order;
  }

  $effect(() => {
    const treeRoot = projectRoot.replace(/\/+$/, '');
    void sortDirection;
    treeData = loadedNodes.map((node) => ({
      ...node,
      treePath: node.relativePath,
      treeParentPath: node.parentPath === treeRoot ? '' : explorerRelativeDir(treeRoot, node.parentPath),
      hasChildren: node.isDirectory,
      expanded: expanded.has(node.path),
      selected: node.path === fileExplorerState.selectedPath
    }));
  });

  $effect(() => {
    const nextTarget = effectiveTarget;
    const nextKey = effectiveTargetKey;
    const fallbackRoot = inspectedCheckout || baseRoot;
    const isVisible = visible;
    return untrack(() => {
      const signal = ownerScope.next();
      const targetChanged = nextKey !== scopedTargetKey;
      if (targetChanged) {
        scopedTargetKey = nextKey;
        if (!nextTarget || nextTarget.kind === 'session') inspectedCheckout = '';
        fileSearch.cancel();
        revealGeneration += 1;
        expanded = new Set();
        pending = null;
        actionError = null;
        fileClipboard = null;
        contextMenuNode = null;
        searchText = '';
      }
      if (isVisible && nextTarget) {
        activateFileExplorer(nextTarget, fallbackRoot, false, signal);
        void loadCheckouts(nextTarget, signal);
        void watchExplorerFileTree(fallbackRoot, watchScope.next());
      } else if (targetChanged) {
        activateFileExplorer(null, '', false);
      }
      return () => stopFileExplorerScan(signal);
    });
  });

  $effect(() => {
    const rev = workbenchSignalsStore.fileTreeRevision;
    if (!visible || rev === lastSignalRevision) return;
    lastSignalRevision = rev;
    untrack(() => refreshFileExplorer());
  });

  $effect(() => {
    const query = searchText.trim();
    const includeExcluded = fileExplorerState.includeExcluded;
    const isVisible = visible;
    const isListed = listed;
    const activeTarget = effectiveTarget;
    return untrack(() => {
      if (!query || !isVisible || !isListed || !activeTarget) {
        fileSearch.cancel();
        return;
      }
      void fileSearch.runPage({
        target: activeTarget,
        query,
        includeExcluded,
        ownership: fileExplorerState.ownership,
        replace: true
      });
    });
  });

  $effect(() => {
    if (!visible) contextMenuNode = null;
  });

  $effect(() => {
    if (!entryField) return;
    entryField.focus();
    entryField.select();
  });

  $effect(() => {
    void displayedTreeData.length;
    if (!treeScroll) return;
    const maxScrollTop = Math.max(0, treeScroll.scrollHeight - treeScroll.clientHeight);
    if (treeScroll.scrollTop > maxScrollTop) treeScroll.scrollTop = maxScrollTop;
  });

  async function loadCheckouts(activeTarget: WorkbenchTarget, signal: AbortSignal): Promise<void> {
    if (viewing) { checkouts = []; return; }
    const list = await fetchExplorerCheckouts(activeTarget, signal);
    if (signal.aborted) return;
    const unique = new Map<string, ExplorerCheckoutOption>();
    for (const item of list) {
      const key = canonicalExplorerPath(item.path);
      if (key) unique.set(key, item);
    }
    checkouts = [...unique.values()];
  }

  function collapsePath(path: string): void {
    unloadExplorerDirectory(path);
    expanded = new Set([...expanded].filter((c) => c !== path && !c.startsWith(`${path}/`)));
  }

  async function onSearchResultClicked(node: FilesTreeItem): Promise<void> {
    if (!effectiveTarget) return;
    const generation = ++revealGeneration;
    searchText = '';
    const ancestors = await revealExplorerPath(node.path, ownerScope.signal);
    if (ownerScope.signal.aborted || generation !== revealGeneration) return;
    expanded = new Set([...expanded, ...ancestors]);
    selectExplorerPath(node.path);
    if (!node.isDirectory) workbenchNavigationStore.openFile({ target: effectiveTarget, path: node.relativePath });
  }

  function onTreeNodeClicked(node: FilesTreeItem): void {
    if (node.searchResult) { void onSearchResultClicked(node); return; }
    if (node.isDirectory) {
      if (expanded.has(node.path)) collapsePath(node.path);
      else {
        expanded = new Set([...expanded, node.path]);
        void loadExplorerDirectory(node.path, node.depth + 1);
      }
      return;
    }
    selectExplorerPath(node.path);
    if (effectiveTarget) workbenchNavigationStore.openFile({ target: effectiveTarget, path: node.relativePath });
  }

  function beginEntry(node: FilesTreeItem, kind: PendingFileEntry['kind']): void {
    if (!canMutate()) { actionError = mutationReason(); return; }
    actionError = null;
    if (kind !== 'rename' && !expanded.has(node.path)) {
      expanded = new Set([...expanded, node.path]);
      void loadExplorerDirectory(node.path, node.depth + 1);
    }
    pending = { kind, path: node.path, relativePath: node.relativePath };
    pendingName = kind === 'rename' ? node.name : '';
  }

  function beginRootEntry(kind: 'new-file' | 'new-folder'): void {
    if (!canMutate()) { actionError = mutationReason(); return; }
    if (!fileExplorerState.root || !rootListed) return;
    actionError = null;
    pending = { kind, path: fileExplorerState.root, relativePath: '' };
    pendingName = '';
  }

  async function commitEntry(): Promise<void> {
    const entry = pending;
    const name = pendingName.trim();
    pending = null;
    if (!entry || !name || name.includes('/') || !effectiveTarget) return;
    if (!canMutate()) { actionError = mutationReason(); return; }
    const signal = actionScope.next();
    try {
      await commitExplorerEntry({
        target: effectiveTarget,
        projectRoot,
        entry,
        name,
        ownership: fileExplorerState.ownership,
        signal,
        onRenamed: collapsePath
      });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) actionError = describeError(error);
    }
  }

  async function runAction(node: FilesTreeItem, id: string): Promise<void> {
    actionError = null;
    if (MUTATING_ACTIONS.has(id) && !canMutate()) { actionError = mutationReason(); return; }
    try {
      if (id === 'new-file' || id === 'new-folder' || id === 'rename') beginEntry(node, id);
      else if (id === 'copy-path') await navigator.clipboard?.writeText(node.path);
      else if (id === 'reveal-in-finder') await revealExplorerPathInFileManager(node.path);
      else if (id === 'delete' && effectiveTarget) {
        const signal = actionScope.next();
        await trashExplorerItem({
          target: effectiveTarget,
          node,
          ownership: fileExplorerState.ownership,
          signal,
          onDeleted: collapsePath
        });
      } else if (id === 'cut' || id === 'copy') {
        fileClipboard = {
          operation: id,
          path: node.path,
          relativePath: node.relativePath,
          name: node.name,
          isDirectory: node.isDirectory
        };
      } else if (id === 'paste' && fileClipboard && node.isDirectory && effectiveTarget) {
        const signal = actionScope.next();
        await pasteExplorerClipboard({
          target: effectiveTarget,
          projectRoot,
          destinationDir: node,
          clipboard: fileClipboard,
          ownership: fileExplorerState.ownership,
          signal,
          onMoved: (oldPath) => { collapsePath(oldPath); fileClipboard = null; }
        });
      } else if (id === 'open-timeline' && !node.isDirectory) {
        selectExplorerPath(node.path);
        fileHistoryOpen = true;
      } else if (id === 'git-file-history' && !node.isDirectory && effectiveTarget) {
        selectExplorerPath(node.path);
        workbenchNavigationStore.openSecondaryTab('git-history', `${node.name} history`, {
          target: effectiveTarget,
          path: node.relativePath
        });
      } else if (id === 'toggle-excluded') toggleExcludedFiles();
    } catch (error) {
      if (!isSocketAbort(error)) actionError = describeError(error);
    }
  }

  function toggleExcludedFiles(): void {
    const include = !fileExplorerState.includeExcluded;
    if (!include) {
      for (const node of loadedNodes.filter((c) => c.ignored)) collapsePath(node.path);
    }
    setExplorerIncludeExcluded(include);
    refreshFileExplorer();
  }

  async function handleUseSessionCheckout(): Promise<void> {
    if (!readOnlyInspection || checkoutBusy || !projectRoot) return;
    checkoutBusy = true;
    actionError = null;
    try {
      await applySessionCheckoutFromFiles(projectRoot);
    } catch (error) {
      actionError = describeError(error);
    } finally {
      checkoutBusy = false;
    }
  }

  const activeMenuItems = $derived(
    contextMenuNode
      ? buildFilesContextMenuItems({
          node: contextMenuNode,
          canMutate: canMutate(),
          mutationReason: mutationReason(),
          fileClipboard,
          includeExcluded: fileExplorerState.includeExcluded,
          target: effectiveTarget,
          onAction: (node, id) => void runAction(node, id)
        })
      : []
  );

  onDestroy(() => {
    ownerScope.dispose();
    fileSearch.dispose();
    actionScope.dispose();
    watchScope.dispose();
    contextMenuNode = null;
  });
</script>

<div class="files-panel flex h-full min-h-0 w-full flex-col text-foreground" data-testid="files-panel">
  <FilesPanelHeader
    {scopeOptions} {scopeValue} {scopeLabel} bind:scopePickerOpen {readOnlyInspection}
    activated={fileExplorerState.activated} unavailable={fileExplorerState.unavailable}
    {rootListed} scanning={fileExplorerState.scanning} hasRoot={Boolean(fileExplorerState.root)}
    includeExcluded={fileExplorerState.includeExcluded} {sortDirection} {virtualized} {checkoutBusy}
    canUseSessionCheckout={Boolean(inspectedCheckout)} {searchText} bind:filterInput
    onScopeChange={(value) => {
      scopePickerOpen = false;
      const chosen = canonicalExplorerPath(value);
      inspectedCheckout = !chosen || chosen === canonicalExplorerPath(baseRoot) ? '' : chosen;
    }}
    onBeginRootEntry={beginRootEntry}
    onToggleSort={() => (sortDirection = sortDirection === 'ascending' ? 'descending' : 'ascending')}
    onToggleExcluded={toggleExcludedFiles}
    onToggleVirtualized={() => (virtualized = !virtualized)}
    onStopScan={() => stopFileExplorerScan()}
    onRefresh={refreshFileExplorer}
    onUseSessionCheckout={() => void handleUseSessionCheckout()}
    onFilterInput={(value) => (searchText = value)}
  />

  <FilesPanelEmptyStates
    activated={fileExplorerState.activated} hasTarget={Boolean(target)}
    unavailable={fileExplorerState.unavailable} {readOnlyInspection}
    error={fileExplorerState.error} searchError={fileSearch.state.error}
    scanning={fileExplorerState.scanning} loadedCount={loadedNodes.length} {rootListed}
    onRetry={() => effectiveTarget && void scanExplorerRoot(effectiveTarget, projectRoot)}
    onBeginRootEntry={beginRootEntry}
  />

  {#if fileExplorerState.root && actionError}
    <p class="border-b px-3 py-2 text-sm leading-snug text-[var(--color-bad)]">{actionError}</p>
  {/if}

  {#if fileExplorerState.root && pending}
    <div class="entry-bar">
      <Input
        class="h-6 w-full"
        aria-label={pending.kind === 'rename' ? 'Rename path' : 'New path name'}
        placeholder={pending.kind === 'new-folder' ? 'New folder name' : 'New file name'}
        bind:ref={entryField} bind:value={pendingName}
        onkeydown={(event) => {
          if (event.key === 'Enter') { event.preventDefault(); void commitEntry(); }
          else if (event.key === 'Escape') { event.preventDefault(); pending = null; }
        }}
        onblur={() => void commitEntry()}
      />
    </div>
  {/if}

  <FilesPanelTree
    {treeVisible} {virtualized} {renderedRows} {treeWindow} {expanded}
    selectedPath={fileExplorerState.selectedPath} {fileClipboard} {searching}
    searchLoading={fileSearch.state.loading} searchMore={fileSearch.state.more}
    {contextMenuNode} menuItems={activeMenuItems}
    bind:treeScrollTop bind:treeHeight bind:treeScroll
    onNodeClick={onTreeNodeClicked}
    onNodePinOpen={(node, event) => {
      event.stopPropagation();
      if (node.isDirectory || !effectiveTarget) return;
      selectExplorerPath(node.path);
      workbenchNavigationStore.openFile({ target: effectiveTarget, path: node.relativePath });
    }}
    onSelectContextMenuNode={(node) => { selectExplorerPath(node.path); contextMenuNode = node; }}
    onClearContextMenuNode={() => (contextMenuNode = null)}
    onLoadMoreSearch={() => {
      if (!effectiveTarget) return;
      void fileSearch.runPage({
        target: effectiveTarget,
        query: searchText,
        includeExcluded: fileExplorerState.includeExcluded,
        ownership: fileExplorerState.ownership,
        replace: false
      });
    }}
  />

  <FileHistoryPane
    visible={visible && treeVisible} target={effectiveTarget}
    relativePath={selectedFile?.relativePath ?? ''} fileName={selectedFile?.name ?? ''}
    bind:open={fileHistoryOpen}
    onOpenFile={() => effectiveTarget && selectedFile && workbenchNavigationStore.openFile({ target: effectiveTarget, path: selectedFile.relativePath })}
    onOpenLarge={() => effectiveTarget && selectedFile && workbenchNavigationStore.openSecondaryTab('git-history', `${selectedFile.name} history`, { target: effectiveTarget, path: selectedFile.relativePath })}
  />
</div>

<style>
  .entry-bar { padding: 4px 8px; border-bottom: 1px solid var(--color-border); }
</style>

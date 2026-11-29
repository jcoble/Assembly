<script lang="ts">
  /**
   * FilesPanelTree.svelte — virtualized file tree viewport + right-click ContextMenu
   * split from `FilesPanel.svelte` to stay under the 600-line limit while keeping
   * the exact slot-keyed canvas and styling 1:1.
   */
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Folder from '@lucide/svelte/icons/folder';
  import FolderOpen from '@lucide/svelte/icons/folder-open';

  import { Button } from '@/shared/ui/button';
  import * as ContextMenu from '@/shared/ui/context-menu';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import {
    FILE_TREE_ROW_HEIGHT,
    type FileTreeNode,
    type FileTreeWindow
  } from '../model/fileExplorerTreeModel';

  export interface FilesTreeItem extends FileTreeNode {
    treePath: string;
    treeParentPath: string;
    hasChildren: boolean;
    expanded: boolean;
    selected: boolean;
    searchResult?: boolean;
  }

  export interface FilesClipboardEntry {
    operation: 'cut' | 'copy';
    path: string;
    relativePath: string;
    name: string;
    isDirectory: boolean;
  }

  export interface FilesContextMenuItem {
    id: string;
    label: string;
    separatorBefore?: boolean;
    disabled?: boolean;
    danger?: boolean;
    title?: string;
    onselect: () => void;
  }

  interface Props {
    treeVisible: boolean;
    virtualized: boolean;
    renderedRows: readonly FilesTreeItem[];
    treeWindow: FileTreeWindow<FilesTreeItem>;
    expanded: ReadonlySet<string>;
    selectedPath: string | null;
    fileClipboard: FilesClipboardEntry | null;
    searching: boolean;
    searchLoading: boolean;
    searchMore: boolean;
    contextMenuNode: FilesTreeItem | null;
    menuItems: readonly FilesContextMenuItem[];
    treeScrollTop: number;
    treeHeight: number;
    treeScroll: HTMLDivElement | null;
    onNodeClick: (node: FilesTreeItem) => void;
    onNodePinOpen: (node: FilesTreeItem, event: MouseEvent) => void;
    onSelectContextMenuNode: (node: FilesTreeItem) => void;
    onClearContextMenuNode: () => void;
    onLoadMoreSearch: () => void;
  }

  let {
    treeVisible,
    virtualized,
    renderedRows,
    treeWindow,
    expanded,
    selectedPath,
    fileClipboard,
    searching,
    searchLoading,
    searchMore,
    contextMenuNode,
    menuItems,
    treeScrollTop = $bindable(0),
    treeHeight = $bindable(400),
    treeScroll = $bindable(null),
    onNodeClick,
    onNodePinOpen,
    onSelectContextMenuNode,
    onClearContextMenuNode,
    onLoadMoreSearch
  }: Props = $props();

  let menuOpen = $state(false);

  function observeTreeHost(node: HTMLElement) {
    const update = () => {
      const nextHeight = Math.max(1, Math.floor(node.clientHeight));
      if (treeHeight !== nextHeight) treeHeight = nextHeight;
    };
    update();
    const observer = new ResizeObserver(update);
    observer.observe(node);
    return {
      destroy() {
        observer.disconnect();
      }
    };
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (menuOpen && event.key === 'Escape') {
      event.stopPropagation();
      menuOpen = false;
      onClearContextMenuNode();
    }
  }}
/>

{#if menuOpen}
  <div
    class="dismiss-backdrop"
    style="z-index: 249;"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      menuOpen = false;
      onClearContextMenuNode();
    }}
  ></div>
{/if}

<div class="tree-host" class:hidden={!treeVisible} aria-hidden={!treeVisible} use:observeTreeHost>
  <ContextMenu.Root
    bind:open={menuOpen}
    onOpenChange={(open) => {
      if (!open) onClearContextMenuNode();
    }}
  >
    <ContextMenu.Trigger>
      {#snippet child({ props })}
        <div
          {...props}
          class="tree-scroll"
          role="tree"
          tabindex={treeVisible ? 0 : -1}
          aria-label="Project files"
          bind:this={treeScroll}
          onscroll={(event) => (treeScrollTop = event.currentTarget.scrollTop)}
        >
          {#if renderedRows.length === 0}
            <p class="tree-empty">
              {#if searchLoading}
                <WorkingSpinner size={12} /> Searching files…
              {:else}
                Nothing matches that search.
              {/if}
            </p>
          {:else}
            <div
              class="tree-canvas"
              style={`height: ${virtualized ? treeWindow.totalHeight : renderedRows.length * FILE_TREE_ROW_HEIGHT}px`}
            >
              {#each renderedRows as node, rowIndex (rowIndex)}
                <!-- svelte-ignore a11y_no_static_element_interactions -->
                <!-- svelte-ignore a11y_click_events_have_key_events -->
                <div
                  class="tree-node"
                  class:selected={node.path === selectedPath}
                  style={`padding-left: ${node.depth * 16}px; transform: translateY(${(virtualized ? treeWindow.topSpacerHeight : 0) + rowIndex * FILE_TREE_ROW_HEIGHT}px)`}
                  onclick={() => onNodeClick(node)}
                  ondblclick={(event) => onNodePinOpen(node, event)}
                  oncontextmenu={() => onSelectContextMenuNode(node)}
                >
                  <span class="tree-toggle" aria-hidden="true">
                    {#if node.isDirectory}
                      {#if expanded.has(node.path)}
                        <ChevronDown size={12} strokeWidth={2} />
                      {:else}
                        <ChevronRight size={12} strokeWidth={2} />
                      {/if}
                    {/if}
                  </span>
                  <span class="tree-row" class:excluded={node.ignored} title={node.path}>
                    <span class="tree-file-icon" aria-hidden="true">
                      {#if node.isDirectory}
                        {#if expanded.has(node.path)}
                          <FolderOpen size={15} strokeWidth={1.75} />
                        {:else}
                          <Folder size={15} strokeWidth={1.75} />
                        {/if}
                      {:else}
                        <FileIcon fileName={node.name} size={15} />
                      {/if}
                    </span>
                    <span class="tree-name">{node.name}</span>
                    {#if fileClipboard?.path === node.path}
                      <span class="clipboard-mark">{fileClipboard.operation}</span>
                    {/if}
                  </span>
                </div>
              {/each}
            </div>
          {/if}
        </div>
      {/snippet}
    </ContextMenu.Trigger>
    {#if contextMenuNode}
      <ContextMenu.Content class="w-[220px] z-[250] animate-none!" aria-label={`Actions for ${contextMenuNode.name}`}>
        {#each menuItems as item (item.id)}
          {#if item.separatorBefore}<ContextMenu.Separator />{/if}
          <ContextMenu.Item
            variant={item.danger ? 'destructive' : 'default'}
            disabled={item.disabled}
            title={item.title}
            onSelect={item.onselect}
          >
            {item.label}
          </ContextMenu.Item>
        {/each}
      </ContextMenu.Content>
    {/if}
  </ContextMenu.Root>
</div>

{#if treeVisible && searching && searchMore}
  <div class="search-more">
    <Button size="sm" variant="ghost" disabled={searchLoading} onclick={onLoadMoreSearch}>
      {#if searchLoading}
        <WorkingSpinner size={12} />Loading…
      {:else}
        Load more
      {/if}
    </Button>
  </div>
{/if}

<style>
  .tree-host {
    --tree-node-indent-per-level: 16px;
    display: flex;
    height: 0;
    min-height: 0;
    flex: 1;
    overflow: hidden;
    padding: 0 8px 4px;
  }
  .tree-host.hidden {
    display: none;
  }
  .search-more {
    display: flex;
    justify-content: center;
    padding: 2px 8px 6px;
    border-top: 1px solid var(--color-border);
  }
  .tree-row {
    display: flex;
    align-items: center;
    min-width: 0;
    width: 100%;
    gap: 6px;
    color: var(--color-text);
  }
  .tree-row.excluded {
    opacity: 0.55;
  }
  .tree-file-icon {
    display: flex;
    flex: 0 0 14px;
    align-items: center;
    justify-content: center;
    color: var(--muted-foreground);
  }
  .tree-name {
    min-width: 0;
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .clipboard-mark {
    flex: none;
    color: var(--color-text-3);
    font-size: 12px;
    text-transform: uppercase;
  }
  .tree-empty {
    padding: 16px 10px;
    color: var(--color-text-3);
    text-align: center;
  }
  .tree-scroll {
    width: 100%;
    height: 100%;
    min-width: 0;
    min-height: 0;
    overflow-x: hidden;
    overflow-y: auto;
    scrollbar-width: thin;
    scrollbar-color: var(--scrollbar-thumb) transparent;
  }
  .tree-canvas {
    position: relative;
    width: 100%;
  }
  .tree-node {
    position: absolute;
    top: 0;
    left: 0;
    width: 100%;
    display: flex;
    height: 28px;
    min-width: 0;
    align-items: center;
    gap: 6px;
    padding-right: 8px;
    border-radius: 4px;
    font-size: 13px;
    user-select: none;
    cursor: pointer;
  }
  .tree-node:hover {
    background: var(--accent);
  }
  .tree-node.selected {
    background: var(--secondary);
  }
  .tree-toggle {
    display: flex;
    width: 14px;
    height: 28px;
    flex: 0 0 14px;
    align-items: center;
    justify-content: center;
    color: var(--color-text-3);
  }
</style>

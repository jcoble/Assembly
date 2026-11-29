<script lang="ts">
  /**
   * FileTreeRow.svelte — one line of the Files panel's tree.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/FileTreeRow.svelte`.
   */
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Folder from '@lucide/svelte/icons/folder';
  import FolderOpen from '@lucide/svelte/icons/folder-open';

  import { Chip } from '@/shared/ui/chip';
  import * as ContextMenu from '@/shared/ui/context-menu';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { ListRow } from '@/shared/ui/list-row';

  import { filesPanelActions, type FilesPanelActionId } from '../model/fileExplorerActions';
  import type { FileTreeNode } from '../model/fileExplorerTreeModel';

  interface Props {
    node: FileTreeNode;
    expanded: boolean;
    selected: boolean;
    onclick: (node: FileTreeNode) => void;
    onaction: (node: FileTreeNode, id: FilesPanelActionId) => void;
  }
  let { node, expanded, selected, onclick, onaction }: Props = $props();

  let menuOpen = $state(false);
  const actions = $derived(filesPanelActions(node));
  const indent = $derived(node.depth * 12);
</script>

<svelte:window
  onkeydown={(event) => {
    if (menuOpen && event.key === 'Escape') {
      event.stopPropagation();
      menuOpen = false;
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
    }}
  ></div>
{/if}

<ContextMenu.Root bind:open={menuOpen}>
  <ContextMenu.Trigger>
    {#snippet child({ props })}
      <div {...props} class="min-w-0">
        <ListRow {selected} class="h-7" onclick={() => onclick(node)}>
          <span class="shrink-0" style={`width: ${indent}px`} aria-hidden="true"></span>
          <span
            class="flex size-3 shrink-0 items-center justify-center text-muted-foreground"
            aria-hidden="true"
          >
            {#if node.isDirectory}
              {#if expanded}
                <ChevronDown size={12} strokeWidth={2} />
              {:else}
                <ChevronRight size={12} strokeWidth={2} />
              {/if}
            {/if}
          </span>
          <span
            class="flex size-3.5 shrink-0 items-center justify-center text-muted-foreground"
            aria-hidden="true"
          >
            {#if node.isDirectory}
              {#if expanded}
                <FolderOpen size={14} strokeWidth={1.75} />
              {:else}
                <Folder size={14} strokeWidth={1.75} />
              {/if}
            {:else}
              <FileIcon fileName={node.name} size={14} />
            {/if}
          </span>
          <span
            class="min-w-0 flex-1 truncate {node.ignored || node.isDirectory
              ? 'text-muted-foreground'
              : 'text-foreground'}"
            title={node.ignored ? `${node.path} — ignored by git` : node.path}
          >
            {node.name}
          </span>
          {#if node.isDirectory && node.childCount > 0}
            <Chip tone="count">{node.childCount}</Chip>
          {/if}
        </ListRow>
      </div>
    {/snippet}
  </ContextMenu.Trigger>

  <ContextMenu.Content class="w-[200px] z-[250] animate-none!" aria-label="File actions">
    {#each actions as item (item.id)}
      <ContextMenu.Item
        data-testid={`files-menu-${item.id}`}
        variant={item.destructive ? 'destructive' : 'default'}
        onSelect={() => onaction(node, item.id)}
      >
        {item.label}
      </ContextMenu.Item>
    {/each}
  </ContextMenu.Content>
</ContextMenu.Root>

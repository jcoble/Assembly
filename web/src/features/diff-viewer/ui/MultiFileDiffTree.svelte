<script lang="ts">
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import type { GitDiffRecord } from '@/entities/git-repository';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { Input } from '@/shared/ui/input';
  import { parsedDiffOf, type TreeEntry } from '../model/diffRows';

  interface Props {
    filter: string;
    visibleTree: readonly TreeEntry[];
    byPath: ReadonlyMap<string, GitDiffRecord>;
    closedFolders: Record<string, true>;
    activePath: string;
    viewed: Record<string, true>;
    onToggleFolder: (path: string) => void;
    onJumpTo: (path: string) => void;
  }

  let {
    filter = $bindable(''),
    visibleTree,
    byPath,
    closedFolders,
    activePath,
    viewed,
    onToggleFolder,
    onJumpTo
  }: Props = $props();
</script>

<aside class="tree" aria-label="Changed files">
  <Input class="filter" placeholder="Filter files..." bind:value={filter} aria-label="Filter files" />
  <div class="tree-rows">
    {#each visibleTree as entry (entry.kind + entry.path)}
      {#if entry.kind === 'folder'}
        <button
          type="button"
          class="tree-row folder"
          style:padding-left={`${8 + entry.depth * 12}px`}
          aria-expanded={!closedFolders[entry.path]}
          onclick={() => onToggleFolder(entry.path)}
        >
          {#if closedFolders[entry.path]}<ChevronRight size={13} />{:else}<ChevronDown size={13} />{/if}
          <span class="tree-name">{entry.name}</span>
        </button>
      {:else}
        {@const file = byPath.get(entry.path)}
        {@const parsed = file ? parsedDiffOf(file) : null}
        <button
          type="button"
          class="tree-row"
          class:active={activePath === entry.path}
          class:viewed={viewed[entry.path]}
          style:padding-left={`${8 + entry.depth * 12}px`}
          title={entry.path}
          onclick={() => onJumpTo(entry.path)}
        >
          <FileIcon fileName={entry.name} />
          <span class="tree-name">{entry.name}</span>
          {#if parsed}
            <span class="counts"><em>+{parsed.addedCount}</em> <del>-{parsed.removedCount}</del></span>
          {/if}
        </button>
      {/if}
    {/each}
  </div>
</aside>

<style>
  .tree {
    display: flex;
    flex: 0 0 280px;
    flex-direction: column;
    min-width: 0;
    gap: 8px;
    min-height: 0;
    padding: 8px;
    border-left: 1px solid var(--color-border);
  }

  .tree-rows {
    flex: 1 1 auto;
    min-height: 0;
    overflow-y: auto;
  }

  .tree-row {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    min-height: 28px;
    padding-right: 8px;
    border: 0;
    border-radius: 8px;
    background: transparent;
    color: var(--color-text-2);
    cursor: pointer;
    font: inherit;
    text-align: left;
  }

  .tree-row:hover {
    background: var(--color-hover);
    color: var(--color-text);
  }

  .tree-row.active {
    background: var(--color-selected);
    color: var(--color-text);
  }

  .tree-row.viewed {
    opacity: 0.5;
  }

  .tree-row.folder {
    color: var(--color-text-3);
  }

  .tree-row:focus-visible {
    outline: 2px solid var(--color-focus-solid);
    outline-offset: -2px;
  }

  .tree-name {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .counts {
    flex: 0 0 auto;
    font: 12px var(--font-mono);
  }

  .counts em {
    color: var(--color-good);
    font-style: normal;
  }

  .counts del {
    color: var(--color-bad);
    text-decoration: none;
  }
</style>

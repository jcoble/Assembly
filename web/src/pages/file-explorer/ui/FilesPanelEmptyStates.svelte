<script lang="ts">
  /**
   * Empty & error states for `FilesPanel.svelte` (1:1 markup from `mac-command-bar`).
   */
  import FolderTree from '@lucide/svelte/icons/folder-tree';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';

  import { Button } from '@/shared/ui/button';
  import { EmptyState } from '@/shared/ui/empty-state';

  interface Props {
    activated: boolean;
    hasTarget: boolean;
    unavailable: 'checkout-deleted' | null;
    readOnlyInspection: boolean;
    error: string | null;
    searchError: string | null;
    scanning: boolean;
    loadedCount: number;
    rootListed: boolean;
    onRetry: () => void;
    onBeginRootEntry: (kind: 'new-file' | 'new-folder') => void;
  }

  let {
    activated,
    hasTarget,
    unavailable,
    readOnlyInspection,
    error,
    searchError,
    scanning,
    loadedCount,
    rootListed,
    onRetry,
    onBeginRootEntry
  }: Props = $props();
</script>

{#if !activated}
  {#if hasTarget}
    <EmptyState title="Loading files…" body="Reading the selected session's project folder.">
      {#snippet icon()}<FolderTree />{/snippet}
    </EmptyState>
  {:else}
    <EmptyState title="No session selected" body="Pick a session to view its files.">
      {#snippet icon()}<FolderTree />{/snippet}
    </EmptyState>
  {/if}
{:else if unavailable === 'checkout-deleted' && !readOnlyInspection}
  <EmptyState
    title="Checkout/Worktree deleted."
    body="The conversation is still available, but this session’s project files no longer exist."
  >
    {#snippet icon()}<TriangleAlert />{/snippet}
  </EmptyState>
{:else if error && loadedCount === 0}
  <EmptyState title="Could not list the files" body={error}>
    {#snippet icon()}<TriangleAlert />{/snippet}
    {#snippet actions()}
      <Button size="sm" variant="secondary" onclick={onRetry}>Try again</Button>
    {/snippet}
  </EmptyState>
{:else if scanning && loadedCount === 0}
  <EmptyState title="Listing files…" body="Reading this project's top-level entries.">
    {#snippet icon()}<FolderTree />{/snippet}
  </EmptyState>
{:else if loadedCount === 0}
  <EmptyState title="No source files here" body="This folder has no files the app can open.">
    {#snippet icon()}<FolderTree />{/snippet}
    {#snippet actions()}
      <Button
        size="sm"
        variant="secondary"
        disabled={!rootListed || readOnlyInspection}
        onclick={() => onBeginRootEntry('new-file')}
      >
        New file
      </Button>
      <Button
        size="sm"
        variant="secondary"
        disabled={!rootListed || readOnlyInspection}
        onclick={() => onBeginRootEntry('new-folder')}
      >
        New folder
      </Button>
    {/snippet}
  </EmptyState>
{:else}
  {#if error}
    <p class="border-b px-3 py-2 text-sm leading-snug text-[var(--color-bad)]">{error}</p>
  {/if}
  {#if searchError}
    <p class="border-b px-3 py-2 text-sm leading-snug text-[var(--color-bad)]">{searchError}</p>
  {/if}
{/if}

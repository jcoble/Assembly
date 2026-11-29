<script lang="ts">
  /**
   * FilesPanelHeader.svelte — top pill bar + search filter split from `FilesPanel.svelte`
   * to keep every file under the 600-line ceiling while preserving 1:1 markup.
   */
  import { dev } from '$app/environment';
  import ArrowDownAZ from '@lucide/svelte/icons/arrow-down-a-z';
  import ArrowUpZA from '@lucide/svelte/icons/arrow-up-z-a';
  import Eye from '@lucide/svelte/icons/eye';
  import EyeOff from '@lucide/svelte/icons/eye-off';
  import FilePlus from '@lucide/svelte/icons/file-plus';
  import Folder from '@lucide/svelte/icons/folder';
  import FolderPlus from '@lucide/svelte/icons/folder-plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Rows3 from '@lucide/svelte/icons/rows-3';
  import Search from '@lucide/svelte/icons/search';
  import Square from '@lucide/svelte/icons/square';

  import { Button } from '@/shared/ui/button';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import * as Select from '@/shared/ui/select';

  export interface ScopeOption {
    path: string;
    label: string;
  }

  interface Props {
    scopeOptions: readonly ScopeOption[];
    scopeValue: string;
    scopeLabel: string;
    scopePickerOpen: boolean;
    readOnlyInspection: boolean;
    activated: boolean;
    unavailable: 'checkout-deleted' | null;
    rootListed: boolean;
    scanning: boolean;
    hasRoot: boolean;
    includeExcluded: boolean;
    sortDirection: 'ascending' | 'descending';
    virtualized: boolean;
    checkoutBusy: boolean;
    canUseSessionCheckout: boolean;
    searchText: string;
    filterInput: HTMLInputElement | null;
    onScopeChange: (value: string) => void;
    onBeginRootEntry: (kind: 'new-file' | 'new-folder') => void;
    onToggleSort: () => void;
    onToggleExcluded: () => void;
    onToggleVirtualized: () => void;
    onStopScan: () => void;
    onRefresh: () => void;
    onUseSessionCheckout: () => void;
    onFilterInput: (value: string) => void;
  }

  let {
    scopeOptions,
    scopeValue,
    scopeLabel,
    scopePickerOpen = $bindable(false),
    readOnlyInspection,
    activated,
    unavailable,
    rootListed,
    scanning,
    hasRoot,
    includeExcluded,
    sortDirection,
    virtualized,
    checkoutBusy,
    canUseSessionCheckout,
    searchText,
    filterInput = $bindable(null),
    onScopeChange,
    onBeginRootEntry,
    onToggleSort,
    onToggleExcluded,
    onToggleVirtualized,
    onStopScan,
    onRefresh,
    onUseSessionCheckout,
    onFilterInput
  }: Props = $props();
</script>

<svelte:window
  onkeydown={(event) => {
    if (scopePickerOpen && event.key === 'Escape') {
      event.stopPropagation();
      scopePickerOpen = false;
    }
  }}
/>

{#if scopePickerOpen}
  <div
    class="dismiss-backdrop"
    style="z-index: 250;"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      scopePickerOpen = false;
    }}
  ></div>
{/if}

<header class="flex flex-none flex-col gap-2 px-3 pt-1 pb-2" aria-label="Files">
  <div class="flex min-w-0 items-center gap-0.5">
    {#if scopeOptions.length > 0}
      <Select.Root
        type="single"
        bind:open={scopePickerOpen}
        value={scopeValue}
        onValueChange={onScopeChange}
      >
        <Select.Trigger
          size="sm"
          class="min-w-0 max-w-[175px] shrink border-transparent bg-secondary pr-2 pl-2.5 text-[13px] hover:bg-secondary/80 data-[size=sm]:h-7 data-[size=sm]:rounded-full dark:bg-secondary dark:hover:bg-secondary/80 [&>svg:last-child]:size-3"
          aria-label="Folder this panel reads"
        >
          <Folder class="size-[14px] text-muted-foreground" strokeWidth={2} aria-hidden="true" />
          <span class="min-w-0 truncate">
            {scopeLabel}{#if readOnlyInspection} · read-only{/if}
          </span>
        </Select.Trigger>
        <Select.Content class="min-w-[240px] z-[251] animate-none!">
          {#each scopeOptions as option (option.path)}
            <Select.Item value={option.path} label={option.label} />
          {/each}
        </Select.Content>
      </Select.Root>
    {/if}
    <span class="flex-1"></span>
    {#if activated && unavailable === null}
      {#if dev}
        <IconButton
          label={virtualized
            ? 'Showing visible rows only (dev only). Click to show every row'
            : 'Showing every row (dev only). Click to show visible rows only'}
          onclick={onToggleVirtualized}
        >
          <Rows3 class="size-[14px]" strokeWidth={2} aria-hidden="true" />
        </IconButton>
      {/if}
      <IconButton
        label="New file"
        disabled={!rootListed || readOnlyInspection}
        onclick={() => onBeginRootEntry('new-file')}
      >
        <FilePlus class="size-[14px]" />
      </IconButton>
      <IconButton
        label="New folder"
        disabled={!rootListed || readOnlyInspection}
        onclick={() => onBeginRootEntry('new-folder')}
      >
        <FolderPlus class="size-[14px]" />
      </IconButton>
      <IconButton
        label={sortDirection === 'ascending'
          ? 'Sorted A to Z. Click to sort Z to A'
          : 'Sorted Z to A. Click to sort A to Z'}
        onclick={onToggleSort}
      >
        {#if sortDirection === 'ascending'}
          <ArrowDownAZ class="size-[14px]" />
        {:else}
          <ArrowUpZA class="size-[14px]" />
        {/if}
      </IconButton>
      <IconButton
        label={includeExcluded ? 'Hide excluded files' : 'Show excluded files'}
        onclick={onToggleExcluded}
      >
        {#if includeExcluded}
          <EyeOff class="size-[14px]" />
        {:else}
          <Eye class="size-[14px]" />
        {/if}
      </IconButton>
      {#if scanning}
        <IconButton label="Stop listing files" onclick={onStopScan}>
          <Square class="size-[14px]" />
        </IconButton>
      {:else}
        <IconButton
          label="List this project's files again"
          disabled={!hasRoot}
          onclick={onRefresh}
        >
          <RefreshCw class="size-[14px]" />
        </IconButton>
      {/if}
    {/if}
  </div>

  {#if readOnlyInspection && canUseSessionCheckout}
    <Button
      size="sm"
      variant="outline"
      class="h-7 self-start rounded-full px-3 text-[13px]"
      disabled={checkoutBusy}
      data-testid="files-use-session-checkout"
      onclick={onUseSessionCheckout}
    >
      {checkoutBusy ? 'Changing…' : 'Use as session folder'}
    </Button>
  {/if}

  {#if activated && unavailable === null}
    <div class="relative">
      <Search
        class="pointer-events-none absolute top-1/2 left-3 size-[14px] -translate-y-1/2 text-muted-foreground"
        aria-hidden="true"
      />
      <Input
        bind:ref={filterInput}
        type="search"
        class="h-8 w-full rounded-[var(--radius-md)] border-transparent bg-muted pr-3 pl-[34px] text-[13px] dark:bg-muted"
        placeholder="Filter files"
        aria-label="Search project files"
        autocomplete="off"
        autocapitalize="none"
        spellcheck={false}
        value={searchText}
        oninput={(event) => onFilterInput(event.currentTarget.value)}
      />
    </div>
  {/if}
</header>

<script lang="ts">
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import X from '@lucide/svelte/icons/x';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import * as Select from '@/shared/ui/select';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type { GitHistoryFilter, GitHistoryRepositoryOption } from '../model/gitHistoryFilters';

  const ALL = '*';

  interface Props {
    currentRoot: string;
    repositoryLabel: string;
    repositories: readonly GitHistoryRepositoryOption[];
    historyPath: string;
    filter: GitHistoryFilter;
    branches: readonly string[];
    authors: readonly string[];
    filtering: boolean;
    shownCount: number;
    totalCount: number;
    footer: string;
    activated: boolean;
    loading: boolean;
    onPickRepository: (path: string) => void;
    onClearHistoryPath: () => void;
    onRefresh: () => void;
  }

  let {
    currentRoot,
    repositoryLabel,
    repositories,
    historyPath,
    filter = $bindable(),
    branches,
    authors,
    filtering,
    shownCount,
    totalCount,
    footer,
    activated,
    loading,
    onPickRepository,
    onClearHistoryPath,
    onRefresh
  }: Props = $props();

  let repoOpen = $state(false);
  let branchOpen = $state(false);
  let authorOpen = $state(false);
  const anyMenuOpen = $derived(repoOpen || branchOpen || authorOpen);

  function closeMenus(): void {
    repoOpen = false;
    branchOpen = false;
    authorOpen = false;
  }
</script>

{#if anyMenuOpen}
  <Select.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        closeMenus();
      }}
    ></div>
  </Select.Portal>
{/if}

<header class="toolbar">
  <Select.Root
    type="single"
    bind:open={repoOpen}
    value={currentRoot}
    onValueChange={(value) => onPickRepository(value)}
  >
    <Select.Trigger
      size="sm"
      class="min-w-0 max-w-[200px]"
      aria-label="Which repository's history to show"
      disabled={repositories.length === 0}
    >
      <span class="filter-label">{repositoryLabel}</span>
    </Select.Trigger>
    <Select.Content>
      {#each repositories as option (option.path)}
        <Select.Item
          value={option.path}
          label={option.branch ? `${option.label} (${option.branch})` : option.label}
        />
      {/each}
    </Select.Content>
  </Select.Root>

  {#if historyPath}
    <span class="history-path" title={historyPath}>{historyPath}</span>
    <IconButton label="Show all repository history" onclick={onClearHistoryPath}>
      <X />
    </IconButton>
  {/if}

  <Select.Root
    type="single"
    bind:open={branchOpen}
    value={filter.branch || ALL}
    onValueChange={(value) => (filter.branch = value === ALL ? '' : value)}
  >
    <Select.Trigger
      size="sm"
      class="min-w-0 max-w-[200px]"
      aria-label="Show one branch, or every branch"
      title="Filters the history shown here. It does not switch the working directory."
    >
      <span class="filter-label">History: {filter.branch || 'all branches'}</span>
    </Select.Trigger>
    <Select.Content>
      <Select.Item value={ALL} label="All branches" />
      {#each branches as branch (branch)}
        <Select.Item value={branch} label={branch} />
      {/each}
    </Select.Content>
  </Select.Root>

  <Select.Root
    type="single"
    bind:open={authorOpen}
    value={filter.author || ALL}
    onValueChange={(value) => (filter.author = value === ALL ? '' : value)}
  >
    <Select.Trigger
      size="sm"
      class="min-w-0 max-w-[180px]"
      aria-label="Show one author, or every author"
    >
      <span class="filter-label">{filter.author || 'All authors'}</span>
    </Select.Trigger>
    <Select.Content>
      <Select.Item value={ALL} label="All authors" />
      {#each authors as author (author)}
        <Select.Item value={author} label={author} />
      {/each}
    </Select.Content>
  </Select.Root>

  <Input
    type="search"
    class="h-7 min-w-[150px] flex-1 max-w-[320px] rounded-[min(var(--radius-md),10px)]"
    placeholder="Search message, hash or author"
    aria-label="Search the loaded commits"
    bind:value={filter.search}
  />

  <span class="toolbar-count" title={footer}>
    {#if filtering}
      {shownCount} of {totalCount}
    {:else if totalCount > 0}
      {totalCount} commits
    {/if}
  </span>

  <IconButton
    label="Read the commit history again"
    size="sm"
    side="bottom"
    disabled={!activated || loading}
    onclick={onRefresh}
  >
    {#if loading}
      <WorkingSpinner size={14} />
    {:else}
      <RefreshCw class="size-3.5" aria-hidden="true" />
    {/if}
  </IconButton>
</header>

<style>
  .toolbar {
    display: flex;
    flex: 0 0 auto;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--color-border);
    background: var(--color-surface);
  }

  .toolbar-count {
    font-size: 12px;
    line-height: 16px;
    color: var(--color-text-3);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }

  .history-path {
    max-width: 260px;
    overflow: hidden;
    padding: 3px 7px;
    border: 1px solid var(--color-border);
    border-radius: 5px;
    color: var(--color-text-2);
    font-size: 12px;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .filter-label {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }
</style>

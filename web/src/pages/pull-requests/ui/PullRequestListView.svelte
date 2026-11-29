<script lang="ts">
  import ArrowRight from '@lucide/svelte/icons/arrow-right';
  import GitMerge from '@lucide/svelte/icons/git-merge';
  import GitPullRequest from '@lucide/svelte/icons/git-pull-request';
  import GitPullRequestClosed from '@lucide/svelte/icons/git-pull-request-closed';
  import GitPullRequestDraft from '@lucide/svelte/icons/git-pull-request-draft';
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import { GitHubSignInCard } from '@/features/github-auth';
  import type { PullRequestSummaryDto } from '@/shared/api';
  import { backendClockStore, exactLocalTime, formatAge } from '@/shared/lib';
  import type { WorkbenchTarget } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import * as Select from '@/shared/ui/select';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { avatarUrl, prState, repoName } from '../model/pullRequestFormat';
  import type { PullRequestScope, PullRequestState } from '../model/pullRequestSearch';
  import PullRequestPanel from './PullRequestPanel.svelte';

  const STATE_ITEMS = [
    { value: 'open', label: 'Open' },
    { value: 'merged', label: 'Merged' },
    { value: 'closed', label: 'Closed' },
    { value: 'all', label: 'All' }
  ];
  const SCOPE_LABELS: Record<PullRequestScope, string> = {
    everyone: 'Everyone',
    mine: 'Mine',
    'needs-review': 'Needs my review'
  };

  interface ProjectOption {
    id: string;
    title: string;
  }

  interface Props {
    target: WorkbenchTarget | null;
    items: readonly PullRequestSummaryDto[];
    cursor: string | null;
    totalCount: number;
    loading: boolean;
    loaded: boolean;
    error: string | null;
    needsGitHubSignIn?: boolean;
    searchInput: string;
    stateFilter: PullRequestState;
    scope: PullRequestScope;
    projectFilter: string;
    projectLabel: string;
    projectOptions: readonly ProjectOption[];
    onSearchKey: (event: KeyboardEvent) => void;
    onSearchInput: () => void;
    onStateChange: (next: PullRequestState) => void;
    onScopeChange: (next: PullRequestScope) => void;
    onProjectChange: (next: string) => void;
    onRefresh: () => void;
    onLoadMore: () => void;
    onSelect: (item: PullRequestSummaryDto) => void;
  }

  let {
    target,
    items,
    cursor,
    totalCount,
    loading,
    loaded,
    error,
    needsGitHubSignIn = false,
    searchInput = $bindable(''),
    stateFilter,
    scope,
    projectFilter,
    projectLabel,
    projectOptions,
    onSearchKey,
    onSearchInput,
    onStateChange,
    onScopeChange,
    onProjectChange,
    onRefresh,
    onLoadMore,
    onSelect
  }: Props = $props();

  let showCreatePanel = $state(false);
  let scopeMenuOpen = $state(false);
  let projectMenuOpen = $state(false);

  function age(value: string): string {
    return formatAge(value, backendClockStore.nowMs);
  }
</script>

{#if scopeMenuOpen || projectMenuOpen}
  <Select.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        scopeMenuOpen = false;
        projectMenuOpen = false;
      }}
    ></div>
  </Select.Portal>
{/if}

{#snippet stateIcon(item: { isDraft: boolean; state: string }, size: number)}
  {@const tone = prState(item).tone}
  {#if tone === 'merged'}
    <GitMerge {size} aria-hidden="true" />
  {:else if tone === 'bad'}
    <GitPullRequestClosed {size} aria-hidden="true" />
  {:else if item.isDraft}
    <GitPullRequestDraft {size} aria-hidden="true" />
  {:else}
    <GitPullRequest {size} aria-hidden="true" />
  {/if}
{/snippet}

{#if showCreatePanel}
  <PullRequestPanel
    {target}
    onClose={() => (showCreatePanel = false)}
    onCreated={onRefresh}
  />
{/if}

<div class="list-view">
  <div class="list-head">
    <h2>Pull requests</h2>
    <div class="list-head-actions">
      {#if target}
        <Button
          variant="secondary"
          size="sm"
          onclick={() => (showCreatePanel = !showCreatePanel)}
          data-testid="pr-open-create"
        >
          <Plus class="size-3.5" aria-hidden="true" />
          New PR
        </Button>
      {/if}
      <IconButton label="Refresh pull requests" disabled={loading} onclick={onRefresh}>
        <RefreshCw />
      </IconButton>
    </div>
  </div>

  <div class="list-filters">
    <Input
      type="search"
      class="search"
      aria-label="Search pull requests"
      placeholder="Search title, branch, author or #number"
      maxlength={150}
      bind:value={searchInput}
      onkeydown={onSearchKey}
      oninput={onSearchInput}
    />
    <SegmentedControl
      size="sm"
      items={STATE_ITEMS}
      value={stateFilter}
      aria-label="Pull request state"
      onValueChange={(value) => onStateChange(value as PullRequestState)}
    />
    <Select.Root
      type="single"
      bind:open={scopeMenuOpen}
      value={scope}
      onValueChange={(value) => onScopeChange(value as PullRequestScope)}
    >
      <Select.Trigger size="sm" aria-label="Whose pull requests">
        {SCOPE_LABELS[scope]}
      </Select.Trigger>
      <Select.Content>
        {#each Object.entries(SCOPE_LABELS) as [value, label] (value)}
          <Select.Item {value} {label} />
        {/each}
      </Select.Content>
    </Select.Root>
    <Select.Root
      type="single"
      bind:open={projectMenuOpen}
      value={projectFilter || '*'}
      onValueChange={(value) => onProjectChange(value === '*' ? '' : value)}
    >
      <Select.Trigger size="sm" aria-label="Filter by project">
        <span class="truncate">{projectLabel}</span>
      </Select.Trigger>
      <Select.Content>
        <Select.Item value="*" label="All local projects" />
        {#each projectOptions as option (option.id)}
          <Select.Item value={option.id} label={option.title} />
        {/each}
      </Select.Content>
    </Select.Root>
  </div>

  {#if needsGitHubSignIn}
    <GitHubSignInCard />
  {:else if error}
    <p class="notice error" role="alert">{error}</p>
  {/if}
  {#if loading && items.length === 0}
    <p class="notice"><WorkingSpinner size={12} /> Loading pull requests…</p>
  {/if}
  {#if loaded && items.length === 0 && !loading && !error && !needsGitHubSignIn}
    <p class="notice">No pull requests match these filters.</p>
  {/if}

  <div class="rows">
    {#each items as item (`${item.repository}#${item.number}`)}
      <button type="button" class="row" onclick={() => onSelect(item)}>
        <span class="row-icon {prState(item).tone}">{@render stateIcon(item, 15)}</span>
        <span class="row-text">
          <span class="row-title">{item.title}</span>
          <span class="row-meta">
            {repoName(item.repository)} #{item.number} · {item.headBranch}
            <ArrowRight size={11} aria-hidden="true" />
            {item.baseBranch}
          </span>
        </span>
        <span class="row-side">
          {#if item.author}
            <img
              class="avatar"
              src={avatarUrl(item.author)}
              alt=""
              width="20"
              height="20"
              loading="lazy"
              decoding="async"
              referrerpolicy="no-referrer"
            />
          {/if}
          {#if item.updatedAt}
            <span title={exactLocalTime(item.updatedAt)}>{age(item.updatedAt)} ago</span>
          {/if}
        </span>
      </button>
    {/each}
    {#if cursor}
      <Button variant="ghost" size="sm" class="mt-2" disabled={loading} onclick={onLoadMore}>
        {#if loading}
          <WorkingSpinner size={12} /> Loading…
        {:else}
          Load more · {items.length} of {totalCount}
        {/if}
      </Button>
    {/if}
  </div>
</div>

<style>
  .list-view { display: flex; flex-direction: column; gap: var(--space-3); min-height: 0; flex: 1; padding: var(--space-5) var(--space-6) 0; }
  .list-head { display: flex; align-items: center; justify-content: space-between; gap: var(--space-2); }
  .list-head h2 { font-size: var(--text-heading); font-weight: var(--text-heading-weight); margin: 0; }
  .list-head-actions { display: flex; align-items: center; gap: var(--space-2); }
  .list-filters { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); }
  .list-filters :global(.search) { flex: 1 1 260px; max-width: 420px; }
  .notice { font-size: var(--text-quiet); color: var(--color-text-3); margin: var(--space-3) 0; }
  .notice.error { color: var(--color-bad); }
  .rows { flex: 1; min-height: 0; overflow: auto; padding-bottom: var(--space-5); }
  .row { display: flex; align-items: center; gap: var(--space-3); width: 100%; padding: var(--space-2) var(--space-3); border: 0; border-bottom: 1px solid var(--color-border); background: transparent; color: inherit; font: inherit; text-align: left; cursor: pointer; }
  .row:hover { background: var(--color-hover); }
  .row:focus-visible { outline: 2px solid var(--color-focus); outline-offset: -2px; }
  .row-icon { display: flex; flex: none; color: var(--color-good); }
  .row-icon.merged { color: var(--color-merged); }
  .row-icon.bad { color: var(--color-bad); }
  .row-icon.idle { color: var(--color-text-3); }
  .row-text { display: flex; flex-direction: column; gap: 2px; min-width: 0; flex: 1; }
  .row-title, .row-meta { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .row-title { font-size: var(--text-body); }
  .row-meta { display: flex; align-items: center; gap: 4px; font-size: 12px; color: var(--color-text-3); }
  .row-side { display: flex; align-items: center; gap: var(--space-2); flex: none; font-size: 12px; color: var(--color-text-3); }
  .avatar { width: 20px; height: 20px; flex: none; border-radius: 50%; background: var(--color-elevated); }
</style>

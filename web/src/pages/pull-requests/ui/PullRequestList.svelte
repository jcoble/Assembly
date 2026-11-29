<script lang="ts">
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import { onDestroy, untrack } from 'svelte';
  import { resolveExpectedSourceForTarget } from '@/entities/git-repository';
  import { GitHubSignInCard, githubAuthStore } from '@/features/github-auth';
  import { fetchPullRequests, isSocketAbort } from '@/shared/api';
  import { cn, createAbortScope } from '@/shared/lib';
  import { workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';
  import { IconButton } from '@/shared/ui/icon-button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    beginPullRequestListLoad,
    checkTone,
    createPullRequestListModel,
    describeChecks,
    describePullRequestListSummary,
    failPullRequestList,
    finishPullRequestListLoad,
    type PullRequestListModel
  } from '../model/prList';

  interface Props {
    target: WorkbenchTarget | null;
  }
  let { target }: Props = $props();

  let open = $state(false);
  let model = $state<PullRequestListModel>(createPullRequestListModel());
  const reads = createAbortScope();

  const summary = $derived(describePullRequestListSummary(model));

  onDestroy(() => reads.dispose());

  $effect(() => {
    if (!open) return;
    return untrack(() => githubAuthStore.acquire());
  });

  $effect(() => {
    if (!open) return;
    const isConnected = githubAuthStore.connected;
    untrack(() => {
      if (isConnected && model.state === 'not-signed-in') {
        void load();
      }
    });
  });

  async function load(): Promise<void> {
    if (!target) return;
    const signal = reads.next();
    model = beginPullRequestListLoad(model);
    try {
      const expectedSource = await resolveExpectedSourceForTarget(target, signal);
      if (signal.aborted) return;
      const page = await fetchPullRequests(
        { session: workbenchTargetSessionField(target), state: 'open', expectedSource },
        { signal }
      );
      if (signal.aborted) return;
      model = finishPullRequestListLoad(
        model,
        (page.items ?? []).map((item) => ({
          number: item.number,
          title: item.title,
          url: item.url,
          headBranch: item.headBranch,
          isDraft: item.isDraft,
          checks: 'none',
          checkSummary: ''
        }))
      );
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      model = failPullRequestList(model, error);
    }
  }

  function toggle(): void {
    open = !open;
    if (open && model.state === 'idle') void load();
  }

  const TONE: Record<string, string> = {
    good: 'text-[var(--color-good)]',
    bad: 'text-[var(--color-bad)]',
    attention: 'text-[var(--color-attention)]',
    quiet: 'text-[var(--color-text-3)]'
  };
</script>

<section class="shrink-0 border-b border-[var(--color-border)]" data-testid="pr-list">
  <div class="flex items-center gap-1 px-2 py-1">
    <button
      type="button"
      class="flex min-w-0 flex-1 items-center gap-1 text-left text-[12px]
             tracking-[0.06em] text-[var(--color-text-2)] uppercase transition-colors
             hover:text-[var(--color-text)] focus-visible:ring-3 focus-visible:ring-ring/50
             outline-none"
      aria-expanded={open}
      onclick={toggle}
      data-testid="pr-list-toggle"
    >
      {#if open}
        <ChevronDown class="size-3 shrink-0" aria-hidden="true" />
      {:else}
        <ChevronRight class="size-3 shrink-0" aria-hidden="true" />
      {/if}
      <span>Open pull requests</span>
    </button>
    {#if open}
      <IconButton
        label="Read the open pull requests again"
        size="sm"
        side="bottom"
        class="shrink-0 text-[var(--color-text-2)] hover:bg-[var(--color-elevated)] hover:text-[var(--color-text)]"
        disabled={model.state === 'loading' || !target}
        onclick={() => void load()}
      >
        {#if model.state === 'loading'}
          <WorkingSpinner size={14} />
        {:else}
          <RefreshCw class="size-3.5" aria-hidden="true" />
        {/if}
      </IconButton>
    {/if}
  </div>

  {#if open}
    <div class="px-2 pb-2">
      {#if model.state === 'not-signed-in'}
        <GitHubSignInCard compact />
      {:else if summary}
        <p
          class={cn(
            'text-[12px] leading-[16px]',
            model.state === 'failed'
              ? 'text-[var(--color-bad)]'
              : 'text-[var(--color-text-3)]'
          )}
          data-testid="pr-list-summary"
        >
          {summary}
        </p>
      {/if}

      {#each model.pullRequests as pullRequest (pullRequest.number)}
        <a
          class="mt-1 flex items-center gap-1.5 rounded-[4px] px-1 py-1 transition-colors
                 hover:bg-[var(--color-elevated)] focus-visible:ring-3 focus-visible:ring-ring/50
                 outline-none"
          href={pullRequest.url}
          target="_blank"
          rel="noreferrer"
          title={pullRequest.url}
        >
          <span class="shrink-0 text-[12px] text-[var(--color-text-3)]">#{pullRequest.number}</span>
          <span class="min-w-0 flex-1">
            <span class="block truncate text-[13px] leading-[18px]">{pullRequest.title}</span>
            <span class="block truncate text-[12px] leading-[16px] text-[var(--color-text-3)]">
              {pullRequest.isDraft ? 'Draft · ' : ''}{pullRequest.headBranch}
            </span>
          </span>
          <span
            class={cn('shrink-0 text-[12px] leading-[16px]', TONE[checkTone(pullRequest)])}
            title={describeChecks(pullRequest)}
          >
            {describeChecks(pullRequest)}
          </span>
          <ExternalLink class="size-3 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
        </a>
      {/each}
    </div>
  {/if}
</section>

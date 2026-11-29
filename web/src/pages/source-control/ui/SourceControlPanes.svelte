<script lang="ts">
  import type { Snippet } from 'svelte';
  import {
    gitRepositoryService as defaultService,
    isNotARepositoryError,
    type GitRepositoryService
  } from '@/entities/git-repository';
  import { workbenchNavigationStore } from '@/shared/routing';
  import RepoPane from './RepoPane.svelte';

  const READ_ONLY_REASON = 'This repository is currently read-only.';

  interface Props {
    service?: GitRepositoryService;
    canWrite?: boolean;
    onOpenPullRequest?: () => void;
    body?: Snippet;
  }
  let {
    service = defaultService,
    canWrite = true,
    onOpenPullRequest,
    body
  }: Props = $props();

  const panel = $derived(service.state);
  const notARepository = $derived(
    isNotARepositoryError(panel.statusError) || isNotARepositoryError(panel.historyError)
  );

  function openPullRequests(): void {
    if (onOpenPullRequest) {
      onOpenPullRequest();
      return;
    }
    workbenchNavigationStore.openSecondaryTab('pull-requests', 'Pull requests', {
      target: panel.target
    });
  }
</script>

<div
  class="flex h-full min-h-0 w-full flex-col bg-[var(--color-bg)] text-[var(--color-text)]"
  aria-label="Source control"
>
  <RepoPane
    {panel}
    {service}
    {canWrite}
    readOnlyReason={READ_ONLY_REASON}
    onOpenPullRequest={openPullRequests}
  />

  {#if !panel.activated}
    <p class="px-2 py-2 text-[13px] leading-[18px] text-[var(--color-text-2)]">
      No project selected yet. Pick a session and this panel will show that folder's source control.
    </p>
  {:else if panel.desktopOnly}
    <p class="px-2 py-2 text-[13px] leading-[18px] text-[var(--color-text-2)]">
      Source control runs in the desktop app only. Nothing is loaded here.
    </p>
  {:else if notARepository}
    <p class="px-2 py-2 text-[13px] leading-[18px] text-[var(--color-text-2)]">
      This folder is not a git repository.
    </p>
  {:else if body}
    {@render body()}
  {/if}
</div>

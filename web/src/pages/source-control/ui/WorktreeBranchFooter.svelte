<script lang="ts">
  /**
   * Create branch / New worktree + Stash + Manage worktrees footer for `WorktreeBranchMenu`.
   */
  import Archive from '@lucide/svelte/icons/archive';
  import ArchiveRestore from '@lucide/svelte/icons/archive-restore';
  import type { GitStashItem } from '@/entities/git-repository';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    missingWorktree: boolean;
    canWrite: boolean;
    readOnlyReason: string;
    busy: boolean;
    creatingWorktree: boolean;
    hasChanges: boolean;
    stashes: GitStashItem[];
    newBranch: string;
    nameProblem: string;
    createError: string;
    canCreate: boolean;
    onCreateBranch: () => void;
    onCreateWorktree: () => void;
    onStashAll: () => void;
    onPopLatestStash: (sha: string | null) => void;
    onManageWorktrees: () => void;
  }

  let {
    missingWorktree,
    canWrite,
    readOnlyReason,
    busy,
    creatingWorktree,
    hasChanges,
    stashes,
    newBranch = $bindable(''),
    nameProblem,
    createError,
    canCreate,
    onCreateBranch,
    onCreateWorktree,
    onStashAll,
    onPopLatestStash,
    onManageWorktrees
  }: Props = $props();

  function handleKeydown(event: KeyboardEvent): void {
    if (event.key !== 'Enter') return;
    event.preventDefault();
    onCreateBranch();
  }
</script>

{#if !missingWorktree}
  <div class="border-t border-border/70 px-2.5 py-2">
    <div class="pb-1 text-[10.5px] font-semibold uppercase tracking-[0.07em] text-[var(--color-text-3)]">
      Create
    </div>
    <div class="flex flex-col gap-1.5">
      <Input
        class="h-7 text-[12.5px]"
        placeholder="feature/my-change"
        autocomplete="off"
        spellcheck={false}
        disabled={!canWrite || busy}
        bind:value={newBranch}
        onkeydown={handleKeydown}
        data-testid="new-branch-name"
      />
      {#if nameProblem}
        <p class="m-0 text-[11.5px] text-[var(--color-bad)]" role="alert">{nameProblem}</p>
      {/if}
      {#if createError}
        <p class="m-0 text-[11.5px] text-[var(--color-bad)]" role="alert">{createError}</p>
      {/if}
      <div class="grid grid-cols-2 gap-1.5">
        <Button
          size="xs"
          variant="secondary"
          class="h-7 w-full text-[11.5px]"
          disabled={!canCreate}
          title={canWrite ? 'Create this branch and switch to it' : readOnlyReason}
          data-testid="create-branch"
          onclick={onCreateBranch}
        >
          Switch to new branch
        </Button>
        <Button
          size="xs"
          variant="default"
          class="h-7 w-full text-[11.5px]"
          disabled={!canCreate}
          title={canWrite ? 'Create a dedicated worktree on this branch' : readOnlyReason}
          data-testid="create-worktree"
          onclick={onCreateWorktree}
        >
          {#if creatingWorktree}
            <WorkingSpinner size={11} /> Creating…
          {:else}
            New worktree
          {/if}
        </Button>
      </div>
    </div>
  </div>
{/if}

<div class="flex flex-col gap-1 border-t border-border/70 px-2.5 py-2">
  {#if !missingWorktree && stashes.length > 0}
    <button
      type="button"
      class="flex w-full min-w-0 items-center gap-1.5 rounded-md px-2 py-1 text-left text-[12px] text-foreground transition-colors hover:bg-secondary/60 disabled:opacity-50"
      disabled={!canWrite || busy}
      data-testid="pop-latest-stash"
      onclick={() => onPopLatestStash(stashes[0].sha)}
    >
      <ArchiveRestore class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span class="min-w-0 flex-1 truncate">
        Pop {stashes[0].description || stashes[0].label}
      </span>
    </button>
  {/if}

  <div class="flex items-center justify-between gap-2">
    <Button
      size="xs"
      variant="secondary"
      class="h-7 gap-1 px-2 text-[11.5px]"
      disabled={missingWorktree || !canWrite || busy || !hasChanges}
      data-testid="stash-all-changes"
      onclick={onStashAll}
    >
      <Archive class="size-3" aria-hidden="true" />
      Stash all changes
    </Button>

    <button
      type="button"
      class="text-[12px] font-medium text-[var(--color-info,#60a5fa)] hover:underline"
      data-testid="manage-worktrees-link"
      onclick={onManageWorktrees}
    >
      Manage worktrees…
    </button>
  </div>
</div>

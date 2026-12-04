<script lang="ts">
  /**
   * Inline recovery surfaces for Source Control:
   * 1. Explicit `checkout_conflict` recovery bar ("Stash changes & switch" / "Cancel" — never silent stash).
   * 2. Deleted active worktree recovery card ("Switch to main checkout" / "Choose worktree…").
   */
  import AlertTriangle from '@lucide/svelte/icons/alert-triangle';
  import Archive from '@lucide/svelte/icons/archive';

  import { Button } from '@/shared/ui/button';
  import type { PendingBranchConflict } from '../model/branchPicker';

  interface Props {
    conflict?: PendingBranchConflict | null;
    missingWorktree?: boolean;
    missingWorktreeName?: string;
    projectTitle?: string;
    canSwitchToMain?: boolean;
    busy?: boolean;
    onStashAndSwitch?: () => void;
    onCancelConflict?: () => void;
    onSwitchToMain?: () => void;
    onChooseWorktree?: () => void;
  }

  let {
    conflict = null,
    missingWorktree = false,
    missingWorktreeName = 'checkout',
    projectTitle = 'project',
    canSwitchToMain = false,
    busy = false,
    onStashAndSwitch,
    onCancelConflict,
    onSwitchToMain,
    onChooseWorktree
  }: Props = $props();
</script>

{#if conflict}
  <div
    class="flex flex-col gap-2 rounded-lg border border-[color-mix(in_srgb,var(--color-attention)_40%,transparent)] bg-[color-mix(in_srgb,var(--color-attention)_10%,transparent)] p-2.5"
    role="alert"
    data-testid="source-control-conflict-recovery"
  >
    <div class="flex items-start gap-2 text-[12px] leading-snug text-foreground">
      <Archive class="mt-0.5 size-3.5 shrink-0 text-[var(--color-attention)]" aria-hidden="true" />
      <p class="m-0">
        Uncommitted changes would be overwritten switching to
        <strong class="font-semibold">{conflict.branch}</strong>. Stash them explicitly before switching?
      </p>
    </div>
    <div class="flex flex-wrap items-center gap-1.5">
      <Button
        size="xs"
        variant="default"
        class="h-6 px-2.5 text-[11.5px]"
        disabled={busy}
        data-testid="source-control-stash-and-switch"
        onclick={() => onStashAndSwitch?.()}
      >
        Stash changes & switch
      </Button>
      <Button
        size="xs"
        variant="ghost"
        class="h-6 px-2 text-[11.5px]"
        disabled={busy}
        data-testid="source-control-conflict-cancel"
        onclick={() => onCancelConflict?.()}
      >
        Cancel
      </Button>
    </div>
  </div>
{/if}

{#if missingWorktree}
  <div
    class="flex flex-col gap-2.5 rounded-lg border border-[color-mix(in_srgb,var(--color-bad)_45%,transparent)] bg-[color-mix(in_srgb,var(--color-bad)_11%,transparent)] p-3"
    role="alert"
    data-testid="source-control-deleted-worktree-recovery"
  >
    <div class="flex items-start gap-2">
      <AlertTriangle class="mt-0.5 size-4 shrink-0 text-[var(--color-bad)]" aria-hidden="true" />
      <div class="flex min-w-0 flex-col gap-1">
        <p class="m-0 text-[12.5px] font-semibold leading-snug text-foreground">
          Worktree {missingWorktreeName} is missing from disk.
        </p>
        <p class="m-0 text-[12px] leading-snug text-muted-foreground">
          Your session and <strong class="font-medium text-foreground">{projectTitle}</strong> history are safe.
        </p>
      </div>
    </div>

    <div class="flex flex-col items-start gap-1.5">
      {#if canSwitchToMain}
        <Button
          size="xs"
          variant="default"
          class="h-7 px-3 text-[12px] font-medium"
          disabled={busy}
          data-testid="source-control-switch-main-checkout"
          onclick={() => onSwitchToMain?.()}
        >
          Switch to main checkout
        </Button>
      {/if}
      <Button
        size="xs"
        variant="secondary"
        class="h-7 px-3 text-[12px]"
        disabled={busy}
        data-testid="source-control-choose-worktree"
        onclick={() => onChooseWorktree?.()}
      >
        Choose worktree…
      </Button>
    </div>
  </div>
{/if}

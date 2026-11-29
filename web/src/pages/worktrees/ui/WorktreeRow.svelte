<script lang="ts">
  /**
   * WorktreeRow.svelte — one worktree in the panel's list.
   * Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/panels/worktrees/WorktreeRow.svelte.
   */
  import Archive from '@lucide/svelte/icons/archive';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Eraser from '@lucide/svelte/icons/eraser';
  import FolderGit2 from '@lucide/svelte/icons/folder-git-2';
  import ScanSearch from '@lucide/svelte/icons/scan-search';
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import type { Component, Snippet } from 'svelte';

  import { cn } from '@/shared/lib';
  import { Chip } from '@/shared/ui/chip';
  import { HoverActionButton } from '@/shared/ui/hover-actions';
  import { ListRow } from '@/shared/ui/list-row';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type { WorktreeAgentAction, WorktreeAgentActionId } from '../model/worktreeAgentPrompts';
  import type { WorktreeChipTone, WorktreeManagerRow } from '../model/worktreeManagerRows';

  interface Props {
    row: WorktreeManagerRow;
    agentActions: WorktreeAgentAction[];
    expanded: boolean;
    busy: boolean;
    panelBusy: boolean;
    onToggle(): void;
    onAction(id: WorktreeAgentActionId): void;
    onAskClear(): void;
    detail?: Snippet;
  }
  let {
    row,
    agentActions,
    expanded,
    busy,
    panelBusy,
    onToggle,
    onAction,
    onAskClear,
    detail
  }: Props = $props();

  const CHIP = 'h-6 shrink-0 px-2 text-(length:--text-quiet) font-normal';
  const QUIET_CHIP = `${CHIP} bg-foreground/8 text-muted-foreground`;

  const CHIP_TONE: Record<WorktreeChipTone, 'bad' | 'attention' | 'neutral'> = {
    danger: 'bad',
    warn: 'attention',
    info: 'neutral'
  };

  const ICONS: Record<WorktreeAgentActionId, Component> = {
    inspect: ScanSearch,
    'archive-and-remove': Archive,
    remove: Trash2
  };

  function actionLabel(action: WorktreeAgentAction): string {
    if (!action.enabled) return `${action.label} — ${action.disabledReason ?? 'not available'}`;
    if (action.id === 'inspect') {
      return 'Inspect: asks the utility model about this worktree and shows the answer under the row';
    }
    if (action.id === 'archive-and-remove') {
      return 'Archive and remove: starts a session that copies the work somewhere safe, then removes the worktree';
    }
    return 'Remove: starts a session that checks this worktree, warns about anything risky, then removes it';
  }
</script>

<li class={cn('worktree-row rounded-xl transition-colors', expanded && 'bg-foreground/8')}>
  <ListRow selected={expanded} actionsLabel="Worktree actions" onclick={onToggle}>
    <ChevronRight
      class={cn(
        'size-4 shrink-0 text-muted-foreground transition-transform',
        expanded && 'rotate-90'
      )}
      aria-hidden="true"
    />
    <FolderGit2 class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
    <span class="min-w-[8ch] flex-1 truncate font-medium" title={row.path}>{row.branch}</span>
    <span class="flex min-w-0 items-center gap-1.5 overflow-hidden">
      {#if row.isPrimary}
        <Chip class={QUIET_CHIP}>main checkout</Chip>
      {/if}
      {#if row.taskId}
        <Chip class={QUIET_CHIP}>{row.taskId}</Chip>
      {/if}
      {#each row.chips as chip (chip.id)}
        <Chip tone={CHIP_TONE[chip.tone]} class={CHIP}>{chip.short}</Chip>
      {/each}
    </span>
    {#if busy}
      <span class="shrink-0 text-(length:--text-quiet) leading-tight text-muted-foreground">
        <WorkingSpinner size={12} /> Starting…
      </span>
    {/if}

    {#snippet actions()}
      {#if row.folderGone}
        <HoverActionButton
          label="Clear git’s record of this worktree. The folder is already gone, so nothing on disk is touched. You are asked first."
          disabled={panelBusy}
          onclick={onAskClear}
        >
          <Eraser aria-hidden="true" />
        </HoverActionButton>
      {/if}
      {#each agentActions as action (action.id)}
        {@const Icon = ICONS[action.id]}
        <HoverActionButton
          label={actionLabel(action)}
          tone={action.id === 'inspect' ? 'info' : 'default'}
          disabled={!action.enabled || panelBusy}
          onclick={() => onAction(action.id)}
        >
          <Icon aria-hidden="true" />
        </HoverActionButton>
      {/each}
    {/snippet}
  </ListRow>

  {#if expanded && detail}
    <div class="border-t border-border px-(--space-4) pt-(--space-3) pb-(--space-4)">
      {@render detail()}
    </div>
  {/if}
</li>

<style>
  .worktree-row :global([data-slot='list-row'] > button) {
    gap: var(--space-2);
    padding: var(--space-3) var(--space-4);
    font-size: var(--text-body);
  }
  .worktree-row :global([data-slot='hover-actions']) {
    right: var(--space-3);
  }
</style>

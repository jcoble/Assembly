<!-- The top bar's Board button: a badge with what needs the owner, and the board drop-down. -->
<script lang="ts">
  import Columns2 from '@lucide/svelte/icons/columns-2';
  import { untrack } from 'svelte';

  import { machineDirectoryStore } from '@/entities/machine';
  import { sessionDirectoryStore } from '@/entities/session';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { cn, createAbortScope } from '@/shared/lib';
  import { buttonVariants } from '@/shared/ui/button';
  import { fetchBuildBoardPage, subscribeBuildBoardChanges } from '../api/buildBoardSource';
  import { sessionWaitsOnOwner } from '../model/buildBoardRecords';
  import BuildBoardContent from './BuildBoardContent.svelte';

  interface Props {
    open?: boolean;
    hideTrigger?: boolean;
    align?: 'left' | 'right';
    onBadgeChange?: (count: number) => void;
  }

  let {
    open = $bindable(false),
    hideTrigger = false,
    align = 'right',
    onBadgeChange
  }: Props = $props();

  let boardNeedsCount = $state(0);
  let version = $state(0);

  const countScope = createAbortScope();
  const localMachine = $derived(socketConnectionStore.localEngineMachine);

  const openNeedSessionIds = $derived(
    new Set(
      engineStreamStore
        .topicItems('needs_me')
        .filter((item) => item.value.state === 'open' && typeof item.value.sessionId === 'string')
        .map((item) => item.value.sessionId as string)
    )
  );

  const waitingSessions = $derived(
    sessionDirectoryStore.list.filter((session) => sessionWaitsOnOwner(session, openNeedSessionIds))
  );

  const waitingWorkflowSteps = $derived(
    engineStreamStore
      .topicItems('runs')
      .filter((item) => item.key.kind === 'step' && (item.value.needsOwner === true || item.value.state === 'waiting'))
      .length
  );

  const badge = $derived(boardNeedsCount + waitingWorkflowSteps + waitingSessions.length);

  $effect(() => {
    onBadgeChange?.(badge);
  });

  const connectedSignature = $derived(
    machineDirectoryStore.list
      .filter((m) => m.connected)
      .map((m) => m.name)
      .sort()
      .join(',')
  );

  async function recount(): Promise<void> {
    const signal = countScope.next();
    try {
      const page = await fetchBuildBoardPage(signal, 'build-board:badge');
      if (signal.aborted) return;
      const counts = (page.counts && typeof page.counts === 'object' ? page.counts : {}) as Record<string, unknown>;
      boardNeedsCount = typeof counts.needsYou === 'number' ? counts.needsYou : 0;
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        // Keep last count until next push event.
      }
    }
  }

  $effect(() => {
    const machine = localMachine;
    if (!machine) return;
    return untrack(() => {
      const stopRuns = engineStreamStore.watchScope({ machine, topic: 'runs', key: null });
      return () => stopRuns();
    });
  });

  $effect(() => {
    void connectedSignature;
    void socketConnectionStore.status;
    untrack(() => {
      version += 1;
      void recount();
    });
  });

  $effect(() =>
    untrack(() => {
      const stopBoard = subscribeBuildBoardChanges(() => {
        version += 1;
        void recount();
      });
      const stopReconnect = socketConnectionStore.onReconnected(() => {
        version += 1;
        void recount();
      });
      return () => {
        stopReconnect();
        stopBoard();
        countScope.dispose();
      };
    })
  );
</script>

<svelte:window
  onkeydown={(event) => {
    if (open && event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      open = false;
    }
  }}
/>

{#if !hideTrigger}
  <button
    type="button"
    class={cn(buttonVariants({ variant: 'ghost', size: 'sm' }), 'flex-none gap-1.5 rounded-full px-2.5', open && 'bg-accent')}
    aria-label={badge > 0 ? `Board, ${badge} need you` : 'Board'}
    aria-expanded={open}
    aria-haspopup="dialog"
    data-testid="board-button"
    onclick={() => (open = !open)}
  >
    <Columns2 aria-hidden="true" />
    Board
    {#if badge > 0}
      <span
        class="inline-flex h-5 min-w-6 items-center justify-center gap-1 rounded-(--radius-sm) border border-[color-mix(in_srgb,var(--color-attention)_34%,transparent)] bg-(--color-attention-bg) px-1.5 text-xs font-semibold text-(--color-attention) tabular-nums"
        aria-hidden="true"
      ><span class="size-1.5 rounded-full bg-(--color-attention)"></span>{badge > 99 ? '99+' : badge}</span>
    {/if}
  </button>
{/if}

{#if open}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      open = false;
    }}
  ></div>
  <div
    role="dialog"
    aria-label="Board"
    tabindex="-1"
    class="board-popover"
    class:align-left={align === 'left'}
    data-testid="board"
    data-occludes-chat
    onpointerdown={(event) => event.stopPropagation()}
  >
    <BuildBoardContent
      {badge}
      sessions={waitingSessions}
      {version}
      mode="popover"
      onClose={() => (open = false)}
    />
  </div>
{/if}

<style>
  .board-popover {
    position: fixed;
    top: calc(var(--top-bar-height) + 6px);
    right: 8px;
    z-index: 90;
    display: flex;
    flex-direction: column;
    width: min(900px, calc(100vw - 16px));
    max-height: calc(100vh - var(--top-bar-height) - 42px);
    overflow: hidden;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    background: var(--color-surface);
    color: var(--color-text);
    box-shadow: var(--shadow-lg);
  }

  .board-popover.align-left {
    left: 12px;
    right: auto;
  }
</style>

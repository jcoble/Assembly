<!--
  Shared Build Board interior (used by both the top-bar Board popover and the full-frame BuildBoardPage).
  Cards agents write on the left, live state on the right.
-->
<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import Maximize2 from '@lucide/svelte/icons/maximize-2';
  import { untrack } from 'svelte';

  import type { SessionSummary } from '@/entities/session';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import {
    checkBuildBoardNotionConnected,
    readBuildBoard,
    subscribeBuildBoardChanges
  } from '../api/buildBoardSource';
  import type { BuildBoardCardState, BuildBoardMachineSnapshot } from '../model/buildBoardRecords';
  import BuildBoardCards from './BuildBoardCards.svelte';
  import BuildBoardLive from './BuildBoardLive.svelte';

  interface Props {
    badge: number;
    sessions: SessionSummary[];
    version: number;
    mode: 'popover' | 'screen';
    onClose(): void;
  }

  let { badge, sessions, version, mode, onClose }: Props = $props();

  let boards = $state<BuildBoardMachineSnapshot[]>([]);
  let loadedAt = $state<number | null>(null);
  let loadError = $state('');
  let actionError = $state('');
  let notion = $state(false);
  let filter = $state<'all' | BuildBoardCardState>('all');

  const lifeScope = createAbortScope();
  const loadScope = createAbortScope();

  const FILTERS = [
    { value: 'all', label: 'All' },
    { value: 'needs_you', label: 'Needs you' },
    { value: 'running', label: 'Running' },
    { value: 'in_review', label: 'In review' },
    { value: 'done', label: 'Done' }
  ] as const;

  const localMachine = $derived(socketConnectionStore.localEngineMachine);

  $effect(() => {
    const machine = localMachine;
    if (!machine) return;
    return untrack(() => {
      const stopSessions = engineStreamStore.watchScope({ machine, topic: 'sessions', key: null });
      return () => stopSessions();
    });
  });

  $effect(() =>
    untrack(() => {
      void readNotion();
      const stopBoard = subscribeBuildBoardChanges(() => void load());
      const stopReconnect = socketConnectionStore.onReconnected(() => void load());
      return () => {
        stopReconnect();
        stopBoard();
        lifeScope.dispose();
        loadScope.dispose();
      };
    })
  );

  $effect(() => {
    void version;
    void engineStreamStore.revision;
    untrack(() => void load());
  });

  function message(cause: unknown): string {
    return cause instanceof Error ? cause.message : String(cause);
  }

  async function readNotion(): Promise<void> {
    notion = await checkBuildBoardNotionConnected(lifeScope.signal);
  }

  function openSession(ownedId: string, machine: string | null = null): void {
    const localMachine = socketConnectionStore.localEngineMachine;
    const remoteMachine = machine && machine !== 'local' && machine !== localMachine ? machine : null;
    workbenchNavigationStore.jumpToSession({ id: ownedId, machine: remoteMachine });
    onClose();
  }

  async function load(): Promise<void> {
    const signal = loadScope.next();
    const now = new Date();
    const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
    try {
      const found = await readBuildBoard(midnight, signal);
      if (signal.aborted) return;
      boards = found;
      loadedAt = Date.now();
      loadError = '';
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        loadError = `Could not load the board: ${message(cause)}`;
      }
    }
  }

  const count = (state: 'running' | 'in_review' | 'done'): number =>
    boards.reduce((sum, board) => sum + (board.value.counts[state] ?? 0), 0);

  const time = (ms: number): string =>
    new Date(ms).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
</script>

<div class="flex min-h-0 flex-1 flex-col">
  <header class="header">
    <div class="flex min-w-0 items-center gap-3">
      {#if mode === 'screen'}
        <Button variant="ghost" size="sm" onclick={onClose}><ArrowLeft />Back</Button>
      {/if}
      <div class="title-block">
        <p class="eyebrow">Build board</p>
        <h2>{badge === 0 ? 'Nothing needs you' : `${badge} ${badge === 1 ? 'thing needs' : 'things need'} you`}</h2>
        <p class="muted truncate">
          {[
            new Date().toLocaleDateString([], { weekday: 'long', month: 'short', day: 'numeric' }),
            loadedAt ? `updated ${time(loadedAt)}` : null,
            `${count('running')} running`,
            `${count('in_review')} in review`,
            `${count('done')} done today`
          ]
            .filter(Boolean)
            .join(' · ')}
        </p>
      </div>
    </div>
    <div class="flex flex-none items-center gap-2">
      <div class="range-selector" role="group" aria-label="Show">
        {#each FILTERS as item (item.value)}
          <button
            type="button"
            class:active={filter === item.value}
            aria-pressed={filter === item.value}
            onclick={() => (filter = item.value)}
          >
            {item.label}
          </button>
        {/each}
      </div>
      {#if mode === 'popover'}
        <Button
          variant="ghost"
          size="icon-sm"
          title="Open full-screen Build Board"
          aria-label="Open full-screen Build Board"
          onclick={() => {
            onClose();
            workbenchNavigationStore.openFullFrame('build-board');
          }}
        >
          <Maximize2 class="size-3.5" aria-hidden="true" />
        </Button>
      {/if}
    </div>
  </header>

  {#if actionError || loadError}
    <p role="alert" class="flex-none px-3.5 pb-2 text-[13px] text-destructive">{actionError || loadError}</p>
  {/if}

  <div class="grid min-h-0 flex-1 grid-cols-[minmax(0,1fr)_minmax(0,318px)] gap-2.5 px-3.5 pb-3.5">
    <BuildBoardCards
      {boards}
      {notion}
      {filter}
      signal={lifeScope.signal}
      onError={(text) => (actionError = text)}
      onReload={() => void load()}
      {onClose}
      onOpenSession={openSession}
    />
    <BuildBoardLive
      {boards}
      {sessions}
      {notion}
      signal={lifeScope.signal}
      onError={(text) => (actionError = text)}
      onReload={() => void load()}
      onOpenSession={openSession}
    />
  </div>
</div>

<style>
  .header { display: flex; flex: none; justify-content: space-between; align-items: center; gap: 16px; padding: 12px 14px 10px; }
  .title-block { display: grid; gap: 2px; min-width: 0; }
  .eyebrow { margin: 0; color: var(--color-text-3); font-size: 0.75rem; font-weight: 680; letter-spacing: 0.085em; text-transform: uppercase; line-height: 1.2; }
  h2 { margin: 0; font-size: 1.15rem; line-height: 1.2; letter-spacing: -0.028em; font-weight: 600; }
  .muted { margin: 0; color: var(--color-text-2); font-size: 0.76rem; line-height: 1.45; }
  .range-selector { display: flex; flex: none; gap: 2px; padding: 3px; border-radius: var(--radius-md); background: color-mix(in srgb, var(--color-bg) 68%, var(--color-surface)); }
  .range-selector button { min-height: 28px; border-radius: var(--radius-sm); padding: 4px 10px; color: var(--color-text-2); font-size: 13px; cursor: pointer; border: none; background: transparent; }
  .range-selector button:hover { color: var(--color-text); background: var(--color-hover); }
  .range-selector button.active { color: var(--color-text); background: var(--color-elevated); }
  .range-selector button:focus-visible { outline: none; box-shadow: var(--focus-ring); }
</style>

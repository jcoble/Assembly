<!-- Full-frame Build Board screen (`fullFrameScreen === 'build-board'`), Escape or Back returns to workspace. -->
<script lang="ts">
  import { untrack } from 'svelte';

  import { sessionDirectoryStore } from '@/entities/session';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { fetchBuildBoardPage, subscribeBuildBoardChanges } from '../api/buildBoardSource';
  import { sessionWaitsOnOwner } from '../model/buildBoardRecords';
  import BuildBoardContent from './BuildBoardContent.svelte';

  interface Props {
    onBack: () => void;
  }

  let { onBack }: Props = $props();

  let screen: HTMLDivElement | undefined = $state();
  let boardNeedsCount = $state(0);
  const countScope = createAbortScope();
  const localMachine = $derived(socketConnectionStore.localEngineMachine);

  $effect(() => {
    screen?.focus();
  });

  async function recount(): Promise<void> {
    const signal = countScope.next();
    try {
      const page = await fetchBuildBoardPage(signal, 'build-board:screen-badge');
      if (signal.aborted) return;
      const counts = (page.counts && typeof page.counts === 'object' ? page.counts : {}) as Record<string, unknown>;
      boardNeedsCount = typeof counts.needsYou === 'number' ? counts.needsYou : 0;
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        // Keep previous count.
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

  $effect(() =>
    untrack(() => {
      void recount();
      const stopBoard = subscribeBuildBoardChanges(() => void recount());
      const stopReconnect = socketConnectionStore.onReconnected(() => void recount());
      return () => {
        stopReconnect();
        stopBoard();
        countScope.dispose();
      };
    })
  );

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

  const waitingSteps = $derived(
    engineStreamStore
      .topicItems('runs')
      .filter((item) => item.key.kind === 'step' && (item.value.needsOwner === true || item.value.state === 'waiting'))
      .length
  );

  const badge = $derived(boardNeedsCount + waitingSteps + waitingSessions.length);
  function handleWindowKeydown(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || event.defaultPrevented) return;
    if (document.querySelector('[data-occludes-chat]')) return;
    event.preventDefault();
    onBack();
  }
</script>

<svelte:window onkeydown={handleWindowKeydown} />

<div
  bind:this={screen}
  class="board-screen"
  tabindex="-1"
  role="region"
  aria-label="Build Board"
  data-testid="build-board-screen"
>
  <div class="mx-auto flex min-h-0 w-full max-w-[1180px] flex-1 flex-col overflow-hidden rounded-(--radius-lg) border border-(--color-border) bg-(--color-surface)">
    <BuildBoardContent
      {badge}
      sessions={waitingSessions}
      version={engineStreamStore.revision}
      mode="screen"
      onClose={onBack}
    />
  </div>
</div>

<style>
  .board-screen {
    position: absolute;
    inset: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    padding: var(--space-3) var(--space-5) var(--space-5);
    background: var(--color-bg);
    outline: none;
  }
</style>

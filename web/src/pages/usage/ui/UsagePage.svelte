<script lang="ts">
  /**
   * UsagePage.svelte — FSD page modal hosting `UsageWorkspace` with backdrop
   * click + Escape dismissal, `data-occludes-chat`, and scoped Engine `usage`
   * stream & `engine/usage` lifecycle management.
   */
  import { untrack } from 'svelte';
  import { sessionSelectionStore } from '@/entities/session';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import type { UsageDisplayMode } from '../model/usageCurrent.ts';
  import {
    acquireEngineUsageWatch,
    readUsageDisplayMode,
    refreshActiveSessionUsage,
    refreshCurrentUsage,
    refreshUsageHistory,
    syncUsageFromLiveEngineStream,
    writeUsageDisplayMode
  } from '../model/usageStore.svelte.ts';
  import UsageWorkspace from './UsageWorkspace.svelte';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();
  let displayMode = $state<UsageDisplayMode>(readUsageDisplayMode());

  $effect(() => {
    const machine = socketConnectionStore.localEngineMachine;
    return untrack(() => acquireEngineUsageWatch(machine));
  });

  $effect(() => {
    void engineStreamStore.revision;
    untrack(() => syncUsageFromLiveEngineStream());
  });

  $effect(() => {
    const selected = sessionSelectionStore.selected;
    untrack(() => {
      void Promise.allSettled([
        refreshCurrentUsage(null, null),
        refreshUsageHistory(),
        selected
          ? refreshActiveSessionUsage({
              sessionId: selected.id,
              label: selected.title?.trim() || selected.id,
              machine: selected.machine ?? null
            })
          : Promise.resolve(null)
      ]);
    });
  });

  function toggleDisplayMode(): void {
    displayMode = displayMode === 'used' ? 'remaining' : 'used';
    void writeUsageDisplayMode(displayMode);
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onClose();
    }
  }}
/>

<div
  class="modal-backdrop"
  role="presentation"
  data-occludes-chat
  onpointerdown={(event) => {
    if (event.target === event.currentTarget) {
      event.stopPropagation();
      onClose();
    }
  }}
>
  <div
    class="modal-surface"
    role="dialog"
    aria-modal="true"
    aria-label="Stats and Usage"
    tabindex="-1"
    data-occludes-chat
    data-testid="usage-modal"
  >
    <UsageWorkspace {displayMode} onToggleDisplayMode={toggleDisplayMode} {onClose} />
  </div>
</div>

<style>
  .modal-backdrop {
    position: fixed;
    inset: 0;
    z-index: 140;
    display: grid;
    place-items: center;
    padding: 24px;
    background: color-mix(in srgb, var(--color-bg) 74%, transparent);
    backdrop-filter: blur(5px);
  }

  .modal-surface {
    width: min(1120px, calc(100vw - 48px));
    min-width: min(900px, calc(100vw - 48px));
    max-height: min(90vh, 920px);
    overflow: hidden;
    border: 1px solid color-mix(in srgb, var(--color-border) 65%, transparent);
    border-radius: var(--radius-lg, 14px);
    background: var(--color-surface);
    box-shadow: var(--shadow-lg);
  }

  @media (max-width: 700px) {
    .modal-backdrop { padding: 10px; }
    .modal-surface {
      width: calc(100vw - 20px);
      min-width: 0;
      max-height: calc(100vh - 20px);
    }
  }
</style>

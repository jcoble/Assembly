<script lang="ts">
  /**
   * Bottom dock page for Problems.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/components/DockPanel.svelte`.
   * Does not load diagnostics at mount; Refresh activates and fetches on demand.
   */
  import X from '@lucide/svelte/icons/x';

  import { appSettingsStore, type ProblemsLocation } from '@/shared/config';
  import { workbenchNavigationStore } from '@/shared/routing';
  import ProblemsPanel from './ProblemsPanel.svelte';

  interface Props {
    onReset?: () => void;
    onProblemsLocationChange?: (location: ProblemsLocation) => void;
  }
  let { onReset, onProblemsLocationChange }: Props = $props();

  function moveProblems(location: ProblemsLocation): void {
    appSettingsStore.settings.panels.problemsLocation = location;
    if (location === 'hidden') {
      workbenchNavigationStore.bottomDock = null;
    } else {
      workbenchNavigationStore.bottomDock = 'problems';
    }
    onProblemsLocationChange?.(location);
  }
</script>

{#snippet actions()}
  <button
    class="dock-action"
    type="button"
    title="Hide the bottom dock. Settings or Ctrl+Shift+M brings it back."
    onclick={() => moveProblems('hidden')}
  >
    <X size={13} strokeWidth={1.6} />
    Hide
  </button>
  {#if onReset}
    <button class="dock-action" type="button" onclick={onReset}>Reset layout</button>
  {/if}
{/snippet}

<div class="dock-slot">
  <ProblemsPanel headerEnd={actions} />
</div>

<style>
  .dock-slot {
    position: relative;
    height: 100%;
    width: 100%;
    min-height: 0;
  }

  .dock-action {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    flex-shrink: 0;
    height: 28px;
    background: transparent;
    border: 0;
    border-radius: 6px;
    color: var(--color-text-2);
    font-family: inherit;
    font-size: 12px;
    padding: 0 8px;
    cursor: pointer;
    transition: color 120ms, background-color 120ms;
  }

  .dock-action:hover {
    color: var(--color-text);
    background: var(--color-elevated);
  }

  .dock-action:focus-visible {
    outline: none;
    box-shadow: var(--focus-ring);
  }
</style>

<script lang="ts">
  /**
   * ResourcePopover.svelte — floating status-strip popover summarizing live
   * .NET socket/session/machine metrics + host resource footprint and launching
   * ResourceManagerPanel (Footprint, Owned Inventory, or Workspace Space).
   */
  import { untrack } from 'svelte';
  import { Cpu, HardDrive, Layers, RefreshCw, X } from '@lucide/svelte';

  import { machineDirectoryStore } from '@/entities/machine';
  import { sessionDirectoryStore } from '@/entities/session';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import {
    disposeResourceSampleRequests,
    refreshResourceTotals,
    resourceSampleState
  } from '../model/resourceSampleStore.svelte.ts';
  import {
    formatResourceBytes,
    formatResourceCpu
  } from '../model/resourceSampleViewModel.ts';
  import type { ResourceManagerTab } from './ResourceManagerPanel.svelte';

  interface Props {
    onClose: () => void;
    onOpenWorkspace: (tab: ResourceManagerTab) => void;
  }

  let { onClose, onOpenWorkspace }: Props = $props();

  $effect(() =>
    untrack(() => {
      void refreshResourceTotals();
      return () => disposeResourceSampleRequests();
    })
  );

  const totals = $derived(resourceSampleState.totals ?? resourceSampleState.snapshot?.native.totals ?? null);
</script>

<div
  class="resource-popover-card glass-popover"
  role="dialog"
  aria-label="Resources summary"
  data-occludes-chat
  data-testid="resource-popover"
>
  <header class="card-head">
    <div>
      <p class="eyebrow">Live runtime</p>
      <h2>Resource Manager</h2>
    </div>
    <div class="head-actions">
      <button
        type="button"
        class="icon-action"
        aria-label="Refresh host telemetry"
        disabled={resourceSampleState.loading}
        onclick={() => void refreshResourceTotals()}
      >
        {#if resourceSampleState.loading}
          <WorkingSpinner size={12} />
        {:else}
          <RefreshCw size={12} aria-hidden="true" />
        {/if}
      </button>
      <button
        type="button"
        class="icon-action"
        aria-label="Close Resources popover"
        onclick={onClose}
      >
        <X size={13} aria-hidden="true" />
      </button>
    </div>
  </header>

  <div class="stat-grid">
    <div class="stat-row">
      <span>Backend socket</span>
      <strong>
        {socketConnectionStore.status === 'connected'
          ? `Connected (:${socketConnectionStore.snapshot.port})`
          : socketConnectionStore.status}
      </strong>
    </div>
    <div class="stat-row">
      <span>Loaded sessions</span>
      <strong>{sessionDirectoryStore.list.length}</strong>
    </div>
    <div class="stat-row">
      <span>Machines</span>
      <strong>{machineDirectoryStore.list.length}</strong>
    </div>
    <div class="stat-row">
      <span>Needs attention</span>
      <strong>{engineStreamStore.needCount}</strong>
    </div>
  </div>

  {#if totals}
    <div class="footprint-bar">
      <span>CPU <strong>{formatResourceCpu(totals.cpuPercent)}</strong></span>
      <span>Memory <strong>{formatResourceBytes(totals.physicalFootprintBytes)}</strong></span>
      <span>RSS <strong>{formatResourceBytes(totals.rssBytes)}</strong></span>
    </div>
  {:else if resourceSampleState.unavailableReason}
    <p class="gap-note">{resourceSampleState.unavailableReason}</p>
  {:else if resourceSampleState.error}
    <p class="gap-note error">{resourceSampleState.error}</p>
  {/if}

  <div class="actions">
    <button
      type="button"
      class="open-btn primary"
      data-testid="open-resource-manager"
      onclick={() => onOpenWorkspace('footprint')}
    >
      <Cpu size={13} aria-hidden="true" />
      <span>Open Resource Manager</span>
    </button>
    <div class="sub-actions">
      <button
        type="button"
        class="open-btn"
        data-testid="open-resource-inventory"
        onclick={() => onOpenWorkspace('inventory')}
      >
        <Layers size={13} aria-hidden="true" />
        <span>Owned Inventory</span>
      </button>
      <button
        type="button"
        class="open-btn"
        data-testid="open-workspace-space"
        onclick={() => onOpenWorkspace('space')}
      >
        <HardDrive size={13} aria-hidden="true" />
        <span>Workspace Space</span>
      </button>
    </div>
  </div>
</div>

<style>
  .resource-popover-card {
    position: absolute;
    bottom: calc(100% + 8px);
    left: 34px;
    z-index: 90;
    display: grid;
    gap: 10px;
    width: min(340px, calc(100vw - 24px));
    padding: 12px;
    border-radius: var(--radius-md);
    color: var(--color-text);
  }

  .card-head {
    display: flex;
    align-items: flex-start;
    justify-content: space-between;
    gap: 8px;
  }

  h2, p { margin: 0; }
  .eyebrow {
    font-size: 10.5px;
    font-weight: 650;
    letter-spacing: 0.08em;
    text-transform: uppercase;
    color: var(--color-text-3);
  }
  h2 {
    font-size: 14px;
    font-weight: 600;
  }

  .head-actions {
    display: flex;
    align-items: center;
    gap: 4px;
  }

  .icon-action {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 22px;
    height: 22px;
    border: 0;
    border-radius: 5px;
    background: transparent;
    color: var(--color-text-2);
    cursor: pointer;
  }

  .icon-action:hover:not(:disabled) {
    background: var(--color-hover);
    color: var(--color-text);
  }

  .stat-grid {
    display: grid;
    gap: 5px;
    padding: 8px 10px;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: color-mix(in srgb, var(--color-bg) 42%, transparent);
  }

  .stat-row {
    display: flex;
    justify-content: space-between;
    font-size: 12px;
    color: var(--color-text-2);
    font-variant-numeric: tabular-nums;
  }

  .stat-row strong {
    color: var(--color-text);
    font-weight: 550;
  }

  .footprint-bar {
    display: flex;
    justify-content: space-between;
    gap: 6px;
    padding: 6px 9px;
    border-radius: var(--radius-sm);
    background: var(--color-elevated);
    font-size: 11.5px;
    color: var(--color-text-2);
    font-variant-numeric: tabular-nums;
  }

  .footprint-bar strong {
    color: var(--color-text);
  }

  .gap-note {
    font-size: 11.5px;
    line-height: 1.4;
    color: var(--color-text-3);
  }

  .gap-note.error {
    color: var(--color-bad);
  }

  .actions {
    display: grid;
    gap: 6px;
  }

  .sub-actions {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 6px;
  }

  .open-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    min-height: 30px;
    padding: 5px 10px;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: var(--color-elevated);
    color: var(--color-text);
    font: inherit;
    font-size: 12px;
    cursor: pointer;
  }

  .open-btn:hover {
    background: var(--color-hover);
  }

  .open-btn.primary {
    border-color: color-mix(in srgb, var(--color-accent) 40%, transparent);
    background: color-mix(in srgb, var(--color-accent) 14%, var(--color-elevated));
  }
</style>

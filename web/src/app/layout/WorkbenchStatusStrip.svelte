<script lang="ts">
  /**
   * Bottom utility bar matching `mac-command-bar`'s `UtilityStrip.svelte` 1:1:
   * Settings gear · Resources CPU & live stats · Machine location dot · Usage button.
   * Exclusively hosts ResourcePopover, UsagePopover, and AssistanceHost.
   */
  import { Cpu, Settings } from '@lucide/svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { providerOpsStore } from '@/entities/provider';
  import { sessionDirectoryStore, sessionSelectionStore } from '@/entities/session';
  import { AssistanceHost } from '@/pages/assistance';
  import {
    formatResourceBytes,
    formatResourceCpu,
    ResourcePopover,
    resourceSampleState,
    type ResourceManagerTab
  } from '@/pages/resource-manager';
  import { UsagePopover } from '@/pages/usage';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { workbenchNavigationStore } from '@/shared/routing';

  interface Props {
    onOpenResourceWorkspace?: (tab: ResourceManagerTab) => void;
    onOpenUsageWorkspace?: () => void;
  }

  let { onOpenResourceWorkspace, onOpenUsageWorkspace }: Props = $props();

  const activeLocation = $derived.by(() => {
    const selected = sessionSelectionStore.selected;
    if (selected?.machine) {
      const machine = machineDirectoryStore.list.find((m) => m.name === selected.machine);
      return machine?.name ? `Remote · ${machine.name}` : `Remote · ${selected.machine}`;
    }
    return providerOpsStore.localMachineLabel;
  });

  const isConnected = $derived(socketConnectionStore.status === 'connected');
  const isRemote = $derived(Boolean(sessionSelectionStore.selected?.machine));
  const sampleTotals = $derived(
    resourceSampleState.totals ?? resourceSampleState.snapshot?.native.totals ?? null
  );

  function openResourceWorkspace(tab: ResourceManagerTab): void {
    workbenchNavigationStore.closeUtility();
    onOpenResourceWorkspace?.(tab);
  }

  function openUsageWorkspace(): void {
    workbenchNavigationStore.closeUtility();
    onOpenUsageWorkspace?.();
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (workbenchNavigationStore.openUtility !== null && event.key === 'Escape') {
      event.stopPropagation();
      workbenchNavigationStore.closeUtility();
    }
  }}
/>

<footer class="utility-strip" aria-label="Settings, resources and usage">
  <button
    type="button"
    class="utility settings"
    class:open={workbenchNavigationStore.fullFrameScreen === 'settings'}
    aria-label="Settings"
    title="Settings"
    data-testid="settings-gear"
    onclick={() =>
      workbenchNavigationStore.openFullFrame(
        workbenchNavigationStore.fullFrameScreen === 'settings' ? null : 'settings'
      )}
  >
    <Settings size={13} strokeWidth={1.6} aria-hidden="true" />
  </button>

  <button
    type="button"
    class="utility resources"
    class:open={workbenchNavigationStore.openUtility === 'resource-manager'}
    aria-expanded={workbenchNavigationStore.openUtility === 'resource-manager'}
    data-testid="utility-resources"
    onclick={() => workbenchNavigationStore.toggleUtility('resource-manager')}
  >
    <Cpu size={13} strokeWidth={1.6} aria-hidden="true" />
    <span class="values">
      {#if sampleTotals}
        <span class="value">CPU <b>{formatResourceCpu(sampleTotals.cpuPercent)}</b></span>
        <span class="sep" aria-hidden="true">·</span>
        <span class="value">
          Memory <b>{formatResourceBytes(sampleTotals.physicalFootprintBytes)}</b>
        </span>
        <span class="sep" aria-hidden="true">·</span>
        <span class="value">RSS <b>{formatResourceBytes(sampleTotals.rssBytes)}</b></span>
      {:else}
        <span class="value">
          Backend <b>{isConnected ? `:${socketConnectionStore.snapshot.port}` : socketConnectionStore.status}</b>
        </span>
        <span class="sep" aria-hidden="true">·</span>
        <span class="value">Sessions <b>{sessionDirectoryStore.list.length}</b></span>
        <span class="sep" aria-hidden="true">·</span>
        <span class="value">Machines <b>{machineDirectoryStore.list.length}</b></span>
        {#if engineStreamStore.needCount > 0}
          <span class="sep" aria-hidden="true">·</span>
          <span class="value">Needs <b>{engineStreamStore.needCount}</b></span>
        {/if}
      {/if}
    </span>
  </button>

  <span
    class="location"
    data-testid="utility-location"
    title={isRemote ? 'Remote session machine' : 'Running on this machine'}
  >
    <span class="location-dot" class:ok={isConnected} aria-hidden="true"></span>
    <span>{activeLocation}</span>
  </span>

  <button
    type="button"
    class="utility usage"
    class:open={workbenchNavigationStore.openUtility === 'usage'}
    aria-expanded={workbenchNavigationStore.openUtility === 'usage'}
    aria-label="Usage and limits"
    data-testid="utility-usage"
    onclick={() => workbenchNavigationStore.toggleUtility('usage')}
  >
    <span class="label">Usage</span>
  </button>

  {#if workbenchNavigationStore.openUtility !== null}
    <div
      class="dismiss-backdrop"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        workbenchNavigationStore.closeUtility();
      }}
    ></div>
  {/if}

  {#if workbenchNavigationStore.openUtility === 'resource-manager'}
    <ResourcePopover
      onClose={() => workbenchNavigationStore.closeUtility()}
      onOpenWorkspace={openResourceWorkspace}
    />
  {:else if workbenchNavigationStore.openUtility === 'usage'}
    <UsagePopover
      onClose={() => workbenchNavigationStore.closeUtility()}
      onOpenWorkspace={openUsageWorkspace}
    />
  {/if}
</footer>

<AssistanceHost />

<style>
  .utility-strip {
    position: relative;
    display: flex;
    flex: 0 0 28px;
    width: 100%;
    min-width: 0;
    height: 28px;
    align-items: center;
    gap: 6px;
    padding: 0 10px;
    background: var(--color-canvas);
    color: var(--color-text-3);
    font-size: 11.5px;
    user-select: none;
  }

  .utility {
    display: inline-flex;
    min-width: 0;
    height: 20px;
    align-items: center;
    gap: 6px;
    padding: 0 7px;
    border: 0;
    border-radius: 999px;
    background: transparent;
    color: inherit;
    font: inherit;
    line-height: 1;
    cursor: pointer;
  }

  .settings {
    flex: 0 0 auto;
    width: 22px;
    padding: 0;
    justify-content: center;
  }

  .resources {
    flex: 0 1 auto;
    margin-right: auto;
    overflow: hidden;
  }

  .usage {
    flex: 0 0 auto;
  }

  .utility:hover,
  .utility.open {
    background: var(--color-elevated);
    color: var(--color-text);
  }

  .values {
    display: flex;
    min-width: 0;
    align-items: center;
    gap: 7px;
    overflow: hidden;
    white-space: nowrap;
  }

  .value {
    flex: 0 0 auto;
    font-variant-numeric: tabular-nums;
  }

  .value b {
    color: var(--color-text-2);
    font-weight: 500;
  }

  .sep {
    flex: 0 0 auto;
    opacity: 0.45;
  }

  .location {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    gap: 6px;
    color: var(--color-text-2);
    white-space: nowrap;
    padding: 0 4px;
  }

  .location-dot {
    width: 6px;
    height: 6px;
    border-radius: 999px;
    background: var(--color-text-3);
  }

  .location-dot.ok {
    background: var(--color-accent);
  }
</style>

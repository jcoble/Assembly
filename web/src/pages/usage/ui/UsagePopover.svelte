<script lang="ts">
  /**
   * UsagePopover.svelte — floating status-strip popover showing live `.NET`
   * `engine/usage` totals for the active session, live provider quota windows
   * across all discovered ACP providers, and a launcher for Stats & Usage.
   */
  import { untrack } from 'svelte';
  import { RefreshCw, X } from '@lucide/svelte';

  import { providerDirectoryStore } from '@/entities/provider';
  import { sessionSelectionStore } from '@/entities/session';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { backendClockStore } from '@/shared/lib';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import {
    usageDisplayLabel,
    usageDisplayPercent,
    usageProviderLabel,
    usageQuotaWindowLabel,
    usageResetLabel,
    type UsageDisplayMode
  } from '../model/usageCurrent.ts';
  import {
    acquireEngineUsageWatch,
    discoveredUsageProviders,
    readUsageDisplayMode,
    refreshActiveSessionUsage,
    refreshCurrentUsage,
    syncUsageFromLiveEngineStream,
    usageState,
    writeUsageDisplayMode
  } from '../model/usageStore.svelte.ts';
  import type { ProviderUsageSnapshot } from '../model/usageTypes.ts';

  interface Props {
    provider?: string | null;
    instanceId?: string | null;
    onClose: () => void;
    onOpenWorkspace: () => void;
  }

  let { provider = null, instanceId = null, onClose, onOpenWorkspace }: Props = $props();

  const compactNumber = new Intl.NumberFormat('en-US', {
    notation: 'compact',
    maximumFractionDigits: 1
  });
  const currency = new Intl.NumberFormat('en-US', {
    style: 'currency',
    currency: 'USD',
    minimumFractionDigits: 2,
    maximumFractionDigits: 4
  });

  let displayMode = $state<UsageDisplayMode>(readUsageDisplayMode());
  let menuLoading = $state(false);

  const providers = $derived.by(() => {
    const found = discoveredUsageProviders();
    return found.length > 0 ? found : ['provider'];
  });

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
    const forProvider = provider;
    const forInstance = instanceId;
    untrack(() => {
      void refreshAll(selected, forProvider, forInstance);
    });
  });

  async function refreshAll(
    selected: typeof sessionSelectionStore.selected,
    forProvider: string | null,
    forInstance: string | null
  ): Promise<void> {
    menuLoading = true;
    try {
      const tasks: Promise<unknown>[] = [refreshCurrentUsage(forProvider, forInstance)];
      if (selected) {
        tasks.push(
          refreshActiveSessionUsage({
            sessionId: selected.id,
            label: selected.title?.trim() || selected.id,
            machine: selected.machine ?? null
          })
        );
      }
      await Promise.allSettled(tasks);
    } finally {
      menuLoading = false;
    }
  }

  function toggleDisplayMode(): void {
    displayMode = displayMode === 'used' ? 'remaining' : 'used';
    void writeUsageDisplayMode(displayMode);
  }

  function snapshotFor(providerName: string): ProviderUsageSnapshot | null {
    return usageState.currentByProvider[providerName] ?? null;
  }

  function providerTitle(providerName: string): string {
    return (
      providerDirectoryStore.displayNameFor(providerName) || usageProviderLabel(providerName)
    );
  }

  function unavailableMessage(providerName: string, snapshot: ProviderUsageSnapshot | null): string {
    return (
      snapshot?.unavailableReason ??
      `Live ${providerTitle(providerName)} quota is unavailable.`
    );
  }

  function formatCost(costMicros: number | null): string {
    if (costMicros == null) return '—';
    return currency.format(costMicros / 1_000_000);
  }
</script>

<div
  class="card glass-popover"
  role="dialog"
  aria-label="Provider usage"
  data-occludes-chat
  data-testid="usage-live-quota"
>
  <header class="card-header">
    <div>
      <p class="eyebrow">Live quota &amp; engine usage</p>
      <h2>Usage</h2>
    </div>
    <div class="head-actions">
      <button
        class="refresh-button"
        type="button"
        onclick={() => void refreshAll(sessionSelectionStore.selected, provider, instanceId)}
        disabled={menuLoading}
      >
        {#if menuLoading}
          <WorkingSpinner size={13} />Refreshing…
        {:else}
          <RefreshCw size={13} aria-hidden="true" />Refresh
        {/if}
      </button>
      <button
        type="button"
        class="close-btn"
        aria-label="Close Usage popover"
        onclick={onClose}
      >
        <X size={13} aria-hidden="true" />
      </button>
    </div>
  </header>

  {#if usageState.activeSessionUsage}
    {@const live = usageState.activeSessionUsage}
    <article class="session-usage-card" data-testid="usage-active-session">
      <div class="provider-heading">
        <div>
          <strong>Active session</strong>
          <small>{live.label}</small>
        </div>
        <span class="available">Live · engine/usage</span>
      </div>
      <div class="session-metrics">
        <div>
          <small>Tokens</small>
          <strong>{compactNumber.format(live.totalTokens)}</strong>
        </div>
        <div>
          <small>In / Out</small>
          <strong>
            {compactNumber.format(live.inputTokens)} / {compactNumber.format(live.outputTokens)}
          </strong>
        </div>
        <div>
          <small>Cached</small>
          <strong>{compactNumber.format(live.cachedTokens)}</strong>
        </div>
        <div>
          <small>Cost / Tools</small>
          <strong>{formatCost(live.costMicros)} · {live.toolCalls}</strong>
        </div>
      </div>
    </article>
  {:else if usageState.activeSessionError}
    <p class="unavailable">{usageState.activeSessionError}</p>
  {/if}

  <div class="provider-list">
    {#each providers as providerName (providerName)}
      {@const snapshot = snapshotFor(providerName)}
      <article class="provider-card">
        <div class="provider-heading">
          <div>
            <strong>{providerTitle(providerName)}</strong>
            <small>{snapshot?.account ?? 'Local account'}</small>
          </div>
          <span class:available={snapshot?.state === 'available'}>
            {snapshot?.state === 'available' ? 'Live' : 'Not available'}
          </span>
        </div>
        {#if snapshot?.state === 'available' && snapshot.windows.length > 0}
          <div class="quota-list">
            {#each snapshot.windows as window, index (`${window.label}-${window.windowMinutes ?? index}`)}
              <div class="quota-row">
                <div class="quota-copy">
                  <span>{usageQuotaWindowLabel(window)}</span>
                  <small>{usageResetLabel(window.resetsAt, backendClockStore.nowMs)}</small>
                </div>
                <button
                  type="button"
                  class="quota-figure"
                  data-testid="usage-display-toggle"
                  title={displayMode === 'used'
                    ? 'Show how much is left'
                    : 'Show how much has been used'}
                  onclick={toggleDisplayMode}
                >
                  {usageDisplayLabel(window, displayMode)}
                </button>
                <div
                  class="quota-bar"
                  aria-label={`${usageQuotaWindowLabel(window)}, ${usageDisplayLabel(window, displayMode)}`}
                >
                  <i style={`width: ${usageDisplayPercent(window, displayMode)}%`}></i>
                </div>
              </div>
            {/each}
          </div>
        {:else}
          <p class="unavailable">{unavailableMessage(providerName, snapshot)}</p>
        {/if}
      </article>
    {/each}
  </div>

  <button
    type="button"
    class="details"
    data-testid="open-usage-workspace"
    onclick={onOpenWorkspace}
  >
    Open Stats &amp; Usage
  </button>
</div>

<style>
  button { border: 0; font: inherit; cursor: pointer; }
  .refresh-button, .details {
    border-radius: var(--radius-sm, 7px);
    color: var(--color-text);
    background: var(--color-elevated);
  }
  .refresh-button:hover:not(:disabled), .details:hover:not(:disabled) {
    background: var(--color-hover);
  }
  button:focus-visible { outline: none; box-shadow: var(--focus-ring); }
  button:disabled { cursor: not-allowed; opacity: 0.55; }

  .card {
    position: absolute;
    bottom: calc(100% + 8px);
    right: 10px;
    z-index: 90;
    display: grid;
    gap: 11px;
    width: min(400px, calc(100vw - 24px));
    max-height: min(76vh, 620px);
    overflow-y: auto;
    padding: 14px;
    border-radius: var(--radius-lg, 12px);
    color: var(--color-text);
  }

  h2, p { margin: 0; }
  h2 { font-size: 1.05rem; line-height: 1.25; letter-spacing: -0.015em; }
  .eyebrow {
    margin-bottom: 2px;
    color: var(--color-text-3);
    font-size: 0.72rem;
    font-weight: 650;
    letter-spacing: 0.08em;
    text-transform: uppercase;
  }

  .card-header, .provider-heading, .quota-copy {
    display: flex;
    justify-content: space-between;
    gap: 10px;
  }
  .card-header { align-items: flex-start; }
  .head-actions { display: flex; align-items: center; gap: 6px; }

  .refresh-button {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    min-height: 28px;
    padding: 4px 9px;
    color: var(--color-text-2);
    font-size: 0.78rem;
  }

  .close-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 24px;
    border-radius: 5px;
    background: transparent;
    color: var(--color-text-2);
  }
  .close-btn:hover { background: var(--color-hover); color: var(--color-text); }

  .session-usage-card, .provider-card {
    display: grid;
    gap: 10px;
    padding: 11px;
    border: 1px solid color-mix(in srgb, var(--color-border) 50%, transparent);
    border-radius: var(--radius-md, 10px);
    background: color-mix(in srgb, var(--color-elevated) 58%, var(--color-surface));
  }

  .session-metrics {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 6px;
  }

  .session-metrics > div {
    display: grid;
    gap: 1px;
    padding: 6px 8px;
    border-radius: var(--radius-sm);
    background: color-mix(in srgb, var(--color-bg) 45%, transparent);
  }

  .session-metrics small { color: var(--color-text-3); font-size: 11px; }
  .session-metrics strong { font-size: 12.5px; font-variant-numeric: tabular-nums; }

  .provider-list, .quota-list { display: grid; }
  .provider-list { gap: 8px; }
  .provider-heading { align-items: flex-start; }
  .provider-heading > div { display: grid; gap: 2px; min-width: 0; }
  .provider-heading strong { font-size: 0.85rem; }
  .provider-heading small, .quota-copy small {
    color: var(--color-text-3);
    font-size: 0.74rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .provider-heading > span { color: var(--color-text-3); font-size: 0.74rem; white-space: nowrap; }
  .provider-heading > span.available { color: var(--color-good); }
  .quota-list { gap: 10px; }
  .quota-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 6px 10px; align-items: end; }
  .quota-copy { min-width: 0; flex-direction: column; gap: 2px; }
  .quota-copy span { font-size: 0.78rem; font-weight: 570; }
  .quota-figure {
    padding: 0;
    border-radius: 5px;
    background: transparent;
    color: var(--color-text);
    font-size: 0.76rem;
    font-weight: 650;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }
  .quota-figure:hover { color: var(--color-accent); }
  .quota-bar {
    grid-column: 1 / -1;
    height: 6px;
    overflow: hidden;
    border-radius: 999px;
    background: color-mix(in srgb, var(--color-border) 45%, transparent);
  }
  .quota-bar i { display: block; height: 100%; border-radius: inherit; background: var(--color-accent); }
  .unavailable { color: var(--color-text-2); font-size: 0.76rem; line-height: 1.45; }
  .details { width: 100%; min-height: 34px; padding: 7px 10px; color: var(--color-text); font-size: 0.8rem; }
</style>

<script lang="ts">
  /**
   * ResourceDiskSection.svelte — collapsible "Where the space went" disk usage
   * section inside ResourceManagerPanel.
   */
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import { IconButton } from '@/shared/ui/icon-button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    askToReclaimDiskEntry,
    loadResourceDiskUsage,
    resourceDiskState,
    resourceReclaimState
  } from '../model/resourceDiskStore.svelte.ts';
  import type { DiskUsageEntry } from '../model/resourceDiskTypes.ts';
  import {
    buildReclaimRequest,
    formatDiskMeasuredAgo,
    shapeDiskReport
  } from '../model/resourceDiskViewModel.ts';

  interface Props {
    nowMs: number;
  }

  let { nowMs }: Props = $props();
  let diskOpen = $state(false);

  const diskView = $derived(
    resourceDiskState.report ? shapeDiskReport(resourceDiskState.report) : null
  );

  function toggleDisk(): void {
    diskOpen = !diskOpen;
    if (diskOpen && !resourceDiskState.report && !resourceDiskState.loading) {
      void loadResourceDiskUsage();
    }
  }

  function reclaim(entry: DiskUsageEntry): void {
    askToReclaimDiskEntry(entry);
  }
</script>

<section class="disk-group" aria-labelledby="disk-title">
  <div class="row-shell">
    <button
      type="button"
      class="tree-row disk-row"
      aria-expanded={diskOpen}
      onclick={toggleDisk}
    >
      <span class="tree-label">
        <span class:collapsed={!diskOpen} class="disclosure" aria-hidden="true">▾</span>
        <span>
          <small>Disk</small>
          <strong id="disk-title">Where the space went</strong>
        </span>
      </span>
      <span class="metric"></span>
      <span class="metric">{diskView ? diskView.totalLabel : ''}</span>
    </button>
  </div>

  {#if diskOpen}
    {#if resourceDiskState.loading && !diskView}
      <p class="message disk-message">
        <WorkingSpinner size={12} /> Measuring the known large folders…
      </p>
    {/if}
    {#if resourceDiskState.unavailableReason}
      <p class="message disk-message">{resourceDiskState.unavailableReason}</p>
    {/if}
    {#if resourceDiskState.error}
      <p class="message error disk-message">{resourceDiskState.error}</p>
    {/if}
    {#if resourceReclaimState.error}
      <p class="message error disk-message">{resourceReclaimState.error}</p>
    {:else if resourceReclaimState.receipt}
      <p class="message receipt disk-message">{resourceReclaimState.receipt}</p>
    {/if}

    {#if diskView}
      <p class="disk-summary">
        <span>{diskView.reclaimableLabel} of that is build output and installed dependencies.</span>
        <button
          type="button"
          class="quiet-action"
          onclick={() => void loadResourceDiskUsage(true)}
          disabled={resourceDiskState.loading}
        >
          {#if resourceDiskState.loading}<WorkingSpinner size={12} /> Measuring…{:else}Measure again{/if}
        </button>
      </p>
      {#each diskView.sections as section (section.id)}
        <div class="tree-row disk-section-row">
          <span class="tree-label">
            <span>
              <strong>{section.label}</strong>
              <small>
                {section.root || 'App data'} · {formatDiskMeasuredAgo(section.measuredAtMs, nowMs)}
              </small>
            </span>
          </span>
          <span class="metric"></span>
          <span class="metric">{section.sizeLabel}</span>
        </div>
        {#each section.entries as entry (entry.id)}
          <div class="row-shell">
            <div class="tree-row process-row disk-entry-row">
              <span class="process-name">
                <strong>{entry.label}</strong>
                <small>{entry.categoryLabel}{entry.truncated ? ' · at least' : ''}</small>
              </span>
              <span class="metric"></span>
              <span class="metric">{entry.sizeLabel}</span>
            </div>
            {#if buildReclaimRequest(entry)}
              <span class="row-action">
                <IconButton
                  size="xs"
                  label={`Remove ${entry.path}, ${entry.sizeLabel}`}
                  onclick={() => reclaim(entry)}
                >
                  <Trash2 size={12} />
                </IconButton>
              </span>
            {/if}
          </div>
        {/each}
      {/each}
    {/if}
  {/if}
</section>

<style>
  .disk-group {
    border-top: 1px solid var(--color-border);
  }
  .row-shell {
    position: relative;
  }
  .tree-row {
    display: grid;
    grid-template-columns: minmax(0, 1fr) 66px 88px;
    align-items: center;
    box-sizing: border-box;
    min-height: 34px;
    width: 100%;
    padding: 5px 40px 5px 12px;
  }
  button.tree-row {
    border: 0;
    text-align: left;
    color: inherit;
    font: inherit;
    cursor: pointer;
  }
  button.tree-row:hover {
    background: var(--color-hover);
  }
  .disk-row {
    background: var(--color-surface);
  }
  .disk-section-row {
    padding-left: 28px;
    background: color-mix(in srgb, var(--color-surface) 74%, var(--color-bg));
  }
  .process-row {
    min-height: 31px;
    border-top: 1px solid color-mix(in srgb, var(--color-border) 58%, transparent);
    background: var(--color-bg);
  }
  .disk-entry-row {
    padding-left: 38px;
  }
  .disk-summary {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    margin: 0;
    padding: 6px 12px 6px 28px;
    color: var(--color-text-2);
    background: var(--color-bg);
  }
  .quiet-action {
    border: 0;
    border-radius: 4px;
    padding: 5px 7px;
    background: transparent;
    color: var(--color-text-2);
    font: inherit;
    cursor: pointer;
  }
  .quiet-action:hover:not(:disabled) {
    background: var(--color-hover);
    color: var(--color-text);
  }
  .message {
    margin: 0;
    padding: 14px 14px 14px 28px;
    color: var(--color-text-2);
    background: var(--color-bg);
  }
  .error {
    color: var(--color-bad);
    border-bottom: 1px solid var(--color-border);
  }
  .receipt {
    border-bottom: 1px solid var(--color-border);
  }
  .row-action {
    position: absolute;
    top: 50%;
    right: 6px;
    transform: translateY(-50%);
    opacity: 0.6;
  }
  .row-shell:hover .row-action,
  .row-action:focus-within {
    opacity: 1;
  }
  .tree-label,
  .process-name {
    display: flex;
    min-width: 0;
    align-items: center;
    gap: 8px;
  }
  .tree-label > span:last-child,
  .process-name {
    display: grid;
    gap: 1px;
    min-width: 0;
  }
  .tree-label strong,
  .process-name strong {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 560;
  }
  small {
    color: var(--color-text-2);
    font-size: 12px;
  }
  .disclosure {
    display: inline-grid;
    width: 10px;
    place-items: center;
    color: var(--color-text-3);
    transition: transform 120ms ease;
  }
  .disclosure.collapsed {
    transform: rotate(-90deg);
  }
  .metric {
    text-align: right;
    color: var(--color-text-2);
    font-variant-numeric: tabular-nums;
  }
</style>

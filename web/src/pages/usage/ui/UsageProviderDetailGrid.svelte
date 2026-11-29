<script lang="ts">
  /**
   * UsageProviderDetailGrid.svelte — per-provider live quota windows, metrics,
   * 30-day token sparkline, and collapsible Today/Yesterday/30-day rollups.
   */
  import { ChevronDown } from '@lucide/svelte';
  import { providerDirectoryStore } from '@/entities/provider';
  import { backendClockStore, formatMonthDay } from '@/shared/lib';
  import { buildProviderUsageTrend } from '../model/usageAnalytics.ts';
  import {
    usageDisplayLabel,
    usageDisplayPercent,
    usageProviderLabel,
    usageQuotaWindowLabel,
    usageResetLabel,
    type UsageDisplayMode
  } from '../model/usageCurrent.ts';
  import { usageState } from '../model/usageStore.svelte.ts';
  import type { UsageProviderSummaryRow } from '../model/usageTypes.ts';

  interface Props {
    providerNames: readonly string[];
    displayMode: UsageDisplayMode;
    seriesColors: readonly string[];
    onToggleDisplayMode: () => void;
  }

  let { providerNames, displayMode, seriesColors, onToggleDisplayMode }: Props = $props();

  type RollupRange = 'today' | 'yesterday' | '30-days';
  const rollupRanges: ReadonlyArray<{ value: RollupRange; label: string }> = [
    { value: 'today', label: 'Today' },
    { value: 'yesterday', label: 'Yesterday' },
    { value: '30-days', label: 'Last 30 Days' }
  ];

  const integerFormat = new Intl.NumberFormat('en-US');
  const compactNumberFormat = new Intl.NumberFormat('en-US', {
    notation: 'compact',
    maximumFractionDigits: 1
  });
  const compactCurrency = new Intl.NumberFormat('en-US', {
    style: 'currency',
    currency: 'USD',
    maximumFractionDigits: 0
  });
  const preciseCurrency = new Intl.NumberFormat('en-US', {
    style: 'currency',
    currency: 'USD',
    minimumFractionDigits: 2,
    maximumFractionDigits: 2
  });

  function seriesColor(index: number): string {
    return seriesColors[index % seriesColors.length];
  }

  function providerTitle(provider: string): string {
    return providerDirectoryStore.displayNameFor(provider) || usageProviderLabel(provider);
  }

  function visibleTokens(input: number): string {
    return compactNumberFormat.format(input);
  }

  function costLabel(value: number | null): string {
    if (value == null) return 'Unavailable';
    const dollars = value / 1_000_000;
    return dollars >= 100 ? compactCurrency.format(dollars) : preciseCurrency.format(dollars);
  }

  function unpricedLabel(estimate: {
    estimateMicros: number | null;
    unpricedPercent: number;
  }): string | null {
    if (estimate.estimateMicros == null || estimate.unpricedPercent <= 0) return null;
    return `excludes ${estimate.unpricedPercent}% unpriced`;
  }

  function formatLastSeen(value: number | null): string {
    if (value == null) return 'No recent session';
    return `Last seen ${formatMonthDay(new Date(value / 1_000))}`;
  }

  function selectedProviderCard(provider: string): UsageProviderSummaryRow | null {
    return usageState.providerSummary.find((card) => card.provider === provider) ?? null;
  }

  function rollupCard(provider: string, range: RollupRange): UsageProviderSummaryRow | null {
    return usageState.providerRollups[range].find((card) => card.provider === provider) ?? null;
  }

  function providerEstimate(card: UsageProviderSummaryRow | null): {
    estimateMicros: number | null;
    unpricedPercent: number;
  } {
    return {
      estimateMicros: card?.estimatedCostMicros ?? null,
      unpricedPercent: card?.unpricedPercent ?? 0
    };
  }

  function trendPoints(provider: string): string {
    return buildProviderUsageTrend(usageState.providerDailyTotals, provider)
      .map((point) => `${point.x},${point.y}`)
      .join(' ');
  }

  function planLabel(provider: string): string {
    return usageState.currentByProvider[provider]?.account ?? 'Engine stream';
  }

  function quotaUnavailableMessage(snapshot: { unavailableReason: string | null } | null): string {
    return snapshot?.unavailableReason?.trim() || 'Live quota is unavailable.';
  }
</script>

<section class="providers" aria-labelledby="providers-title">
  <div class="section-heading">
    <div>
      <h3 id="providers-title">Provider detail</h3>
      <p class="muted">Live windows and recorded history stay separate, but visible together.</p>
    </div>
    <span class="quiet-label">
      {integerFormat.format(usageState.summary?.eventCount ?? 0)} events
    </span>
  </div>

  <div class="provider-grid">
    {#each providerNames as provider, index (provider)}
      {@const card = selectedProviderCard(provider)}
      {@const snapshot = usageState.currentByProvider[provider] ?? null}
      {@const selectedEstimate = providerEstimate(card)}
      <article class="provider-card">
        <div class="provider-heading">
          <div>
            <h4>{providerTitle(provider)}</h4>
            <span>
              {planLabel(provider)} · {card
                ? formatLastSeen(card.lastSeenAtMicros)
                : 'No history in this range'}
            </span>
          </div>
          <strong>{card ? `${card.rangeSharePercent}%` : '0%'}</strong>
        </div>

        {#if snapshot?.state === 'available' && snapshot.windows.length > 0}
          <div class="live-windows" aria-label={`${providerTitle(provider)} live quota`}>
            {#each snapshot.windows as window, wIdx (`${window.label}-${window.windowMinutes ?? wIdx}`)}
              <div class="live-window">
                <div>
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
                  onclick={onToggleDisplayMode}
                >
                  {usageDisplayLabel(window, displayMode)}
                </button>
                <div class="quota-bar">
                  <i style={`width: ${usageDisplayPercent(window, displayMode)}%`}></i>
                </div>
              </div>
            {/each}
          </div>
        {:else}
          <div class="quota-empty">
            <span>Live quota</span>
            <p>{quotaUnavailableMessage(snapshot)}</p>
          </div>
        {/if}

        <div class="provider-metrics">
          <span>
            <small>Tokens</small>
            <strong>{visibleTokens(card?.totalTokens ?? 0)}</strong>
          </span>
          <span>
            <small>Estimated cost</small>
            <strong>{costLabel(selectedEstimate.estimateMicros)}</strong>
            {#if unpricedLabel(selectedEstimate)}
              <small class="unpriced-note">{unpricedLabel(selectedEstimate)}</small>
            {/if}
          </span>
          <span>
            <small>Sessions</small>
            <strong>{integerFormat.format(card?.sessionCount ?? 0)}</strong>
          </span>
          <span>
            <small>Events / turns</small>
            <strong>
              {integerFormat.format(card?.eventCount ?? 0)} / {integerFormat.format(
                card?.turnCount ?? 0
              )}
            </strong>
          </span>
        </div>

        <div class="trend-block">
          <div><span>Daily tokens</span><small>Last 30 days</small></div>
          <svg
            viewBox="0 0 100 32"
            preserveAspectRatio="none"
            role="img"
            aria-label={`${providerTitle(provider)} daily token trend`}
          >
            <line x1="0" y1="28" x2="100" y2="28"></line>
            <polyline style:stroke={seriesColor(index)} points={trendPoints(provider)}></polyline>
          </svg>
        </div>

        <div class="rollup-list">
          {#each rollupRanges as rollup (rollup.value)}
            {@const rollupData = rollupCard(provider, rollup.value)}
            {@const rollupEstimate = providerEstimate(rollupData)}
            <details>
              <summary>
                <span>{rollup.label}</span>
                <span>
                  {costLabel(rollupEstimate.estimateMicros)}
                  {#if unpricedLabel(rollupEstimate)}
                    <small class="unpriced-note">({unpricedLabel(rollupEstimate)})</small>
                  {/if}
                  · {visibleTokens(rollupData?.totalTokens ?? 0)} tokens
                  <ChevronDown size={14} aria-hidden="true" />
                </span>
              </summary>
              <div class="rollup-detail">
                <span>
                  <small>Sessions</small>
                  <strong>{integerFormat.format(rollupData?.sessionCount ?? 0)}</strong>
                </span>
                <span>
                  <small>Turns</small>
                  <strong>{integerFormat.format(rollupData?.turnCount ?? 0)}</strong>
                </span>
                <span>
                  <small>Models</small>
                  <strong>{rollupData?.modelCount ?? 0}</strong>
                </span>
              </div>
            </details>
          {/each}
        </div>
      </article>
    {/each}
  </div>
</section>

<style>
  h3, h4, p { margin: 0; }
  h3 { font-size: 0.88rem; line-height: 1.35; }
  h4 { font-size: 0.94rem; line-height: 1.3; }
  .muted, small { color: var(--color-text-2); }
  .muted { font-size: 0.76rem; line-height: 1.45; }
  .providers {
    display: grid;
    gap: 13px;
    padding: 15px;
    border: 1px solid color-mix(in srgb, var(--color-border) 36%, transparent);
    border-radius: var(--radius-lg, 12px);
    background: color-mix(in srgb, var(--color-elevated) 38%, var(--color-surface));
  }
  .section-heading, .provider-heading {
    display: flex;
    justify-content: space-between;
    align-items: flex-start;
    gap: 12px;
  }
  .section-heading > div, .provider-heading > div { display: grid; gap: 2px; min-width: 0; }
  .quiet-label { color: var(--color-text-3); font-size: 0.75rem; white-space: nowrap; }
  .provider-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
  .provider-card {
    display: grid;
    align-content: start;
    gap: 13px;
    min-width: 0;
    padding: 14px;
    border-radius: var(--radius-md, 10px);
    background: color-mix(in srgb, var(--color-elevated) 52%, var(--color-surface));
  }
  .provider-heading span { overflow-wrap: anywhere; color: var(--color-text-3); font-size: 0.75rem; }
  .provider-heading > strong { font-size: 1.05rem; font-variant-numeric: tabular-nums; }
  .live-windows { display: grid; gap: 11px; }
  .live-window { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 5px 10px; align-items: end; }
  .live-window > div:first-child { display: grid; gap: 1px; }
  .live-window span, .quota-empty span { font-size: 0.75rem; font-weight: 600; }
  .live-window small { font-size: 0.75rem; }
  .quota-figure {
    border: 0;
    padding: 0;
    border-radius: 5px;
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.75rem;
    font-weight: 650;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
    cursor: pointer;
  }
  .quota-figure:hover { color: var(--color-accent); }
  .quota-bar {
    grid-column: 1 / -1;
    display: flex;
    height: 7px;
    overflow: hidden;
    border-radius: 999px;
    background: color-mix(in srgb, var(--color-border) 32%, transparent);
  }
  .quota-bar i { display: block; height: 100%; background: var(--color-accent); }
  .quota-empty {
    display: grid;
    gap: 2px;
    padding: 9px 10px;
    border-radius: var(--radius-sm, 7px);
    background: color-mix(in srgb, var(--color-bg) 48%, transparent);
  }
  .quota-empty p { color: var(--color-text-2); font-size: 0.75rem; }
  .provider-metrics { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 7px; }
  .provider-metrics > span {
    display: grid;
    gap: 2px;
    min-width: 0;
    padding: 9px 10px;
    border-radius: var(--radius-sm, 7px);
    background: color-mix(in srgb, var(--color-bg) 44%, transparent);
  }
  .provider-metrics small { font-size: 0.75rem; }
  .provider-metrics strong { font-size: 0.82rem; font-variant-numeric: tabular-nums; line-height: 1.25; overflow-wrap: anywhere; }
  .unpriced-note { color: var(--color-text-3); font-size: 0.75rem; font-weight: 500; line-height: 1.25; }
  .trend-block { display: grid; grid-template-columns: 88px minmax(0, 1fr); gap: 10px; align-items: center; }
  .trend-block > div { display: grid; gap: 1px; }
  .trend-block span { font-size: 0.75rem; font-weight: 600; }
  .trend-block small { font-size: 0.75rem; }
  .trend-block svg { width: 100%; height: 38px; overflow: visible; }
  .trend-block line { stroke: color-mix(in srgb, var(--color-border) 35%, transparent); stroke-width: 0.6; vector-effect: non-scaling-stroke; }
  .trend-block polyline { fill: none; stroke-width: 1.5; vector-effect: non-scaling-stroke; }
  .rollup-list { display: grid; }
  .rollup-list details { border-top: 1px solid color-mix(in srgb, var(--color-border) 28%, transparent); }
  .rollup-list summary {
    display: flex;
    justify-content: space-between;
    gap: 12px;
    padding: 9px 2px;
    border-radius: 5px;
    cursor: pointer;
    list-style: none;
    color: var(--color-text-2);
    font-size: 0.75rem;
  }
  .rollup-list summary::-webkit-details-marker { display: none; }
  .rollup-list summary > span:last-child {
    display: inline-flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 4px;
    color: var(--color-text);
    font-variant-numeric: tabular-nums;
    text-align: right;
  }
  .rollup-list details[open] summary :global(svg) { transform: rotate(180deg); }
  .rollup-detail { display: grid; grid-template-columns: repeat(3, 1fr); gap: 7px; padding: 1px 2px 10px; }
  .rollup-detail > span { display: grid; gap: 1px; }
  .rollup-detail small, .rollup-detail strong { font-size: 0.75rem; }
  .rollup-detail strong { font-variant-numeric: tabular-nums; }
  @media (max-width: 900px) { .provider-grid { grid-template-columns: 1fr; } }
</style>

<script lang="ts">
  import { RefreshCw, X } from '@lucide/svelte';

  import { providerDirectoryStore } from '@/entities/provider';
  import { formatMonthDay } from '@/shared/lib';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import {
    buildUsageHeatmap,
    usageRangeLabel,
    usageRangeOptions
  } from '../model/usageAnalytics.ts';
  import { USAGE_COST_RATE_VERSION } from '../model/usageCostModel.ts';
  import { usageProviderLabel, type UsageDisplayMode } from '../model/usageCurrent.ts';
  import {
    discoveredUsageProviders,
    refreshUsageHistory,
    selectUsageRange,
    usageState
  } from '../model/usageStore.svelte.ts';
  import type { UsageProviderSummaryRow } from '../model/usageTypes.ts';
  import UsageProviderDetailGrid from './UsageProviderDetailGrid.svelte';

  interface Props {
    onClose?: () => void;
    displayMode?: UsageDisplayMode;
    onToggleDisplayMode?: () => void;
  }

  let {
    onClose = () => undefined,
    displayMode = 'used',
    onToggleDisplayMode = () => undefined
  }: Props = $props();

  const SERIES_COLORS = [
    'var(--color-accent)',
    'var(--color-live)',
    'var(--color-attention)',
    'var(--color-merged)'
  ] as const;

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
  const donutRadius = 39;
  const donutCircumference = 2 * Math.PI * donutRadius;

  const providerNames = $derived.by(() => {
    const found = discoveredUsageProviders();
    return found.length > 0 ? found : ['engine'];
  });

  const totalTokens = $derived(usageState.summary?.totalTokens ?? 0);
  const cacheShare = $derived(usageState.summary?.cacheSharePercent ?? 0);
  const heatmapDays = $derived(buildUsageHeatmap(usageState.dailyTotals, usageState.range));
  const estimatedCost = $derived({
    estimateMicros:
      usageState.providerSummary[0]?.rangeEstimatedCostMicros ??
      usageState.summary?.estimatedCostMicros ??
      null,
    unpricedPercent: usageState.providerSummary[0]?.rangeUnpricedPercent ?? 0
  });
  const bestDay = $derived(usageState.dailyTotals[0]?.bestDay ?? null);
  const knownProviderCostTotal = $derived(estimatedCost.estimateMicros ?? 0);

  function seriesColor(index: number): string {
    return SERIES_COLORS[index % SERIES_COLORS.length];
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

  function formatDay(day: string): string {
    const parsed = new Date(`${day}T00:00:00`);
    return Number.isNaN(parsed.getTime()) ? day : formatMonthDay(parsed);
  }

  function selectedProviderCard(provider: string): UsageProviderSummaryRow | null {
    return usageState.providerSummary.find((card) => card.provider === provider) ?? null;
  }

  function selectedProviderEstimate(provider: string): {
    estimateMicros: number | null;
    unpricedPercent: number;
  } {
    const card = selectedProviderCard(provider);
    return {
      estimateMicros: card?.estimatedCostMicros ?? null,
      unpricedPercent: card?.unpricedPercent ?? 0
    };
  }

  function mixWidth(value: number): number {
    return totalTokens === 0 ? 0 : (value / totalTokens) * 100;
  }

  function donutLength(provider: string): number {
    const cost = selectedProviderCard(provider)?.estimatedCostMicros ?? 0;
    return knownProviderCostTotal === 0 ? 0 : (cost / knownProviderCostTotal) * donutCircumference;
  }

  function donutOffsetAt(index: number): number {
    let offset = 0;
    for (let i = 0; i < index; i += 1) {
      offset -= donutLength(providerNames[i]);
    }
    return offset;
  }
</script>

<section
  class="workspace"
  data-testid="usage-workspace"
  aria-label="Stats and Usage"
  aria-busy={usageState.loading}
>
  <header class="workspace-header">
    <div class="title-block">
      <p class="eyebrow">Stats &amp; Usage</p>
      <h2>Local usage, clearly accounted for</h2>
      <p class="muted">Live .NET Engine usage stream &amp; private session accounting.</p>
    </div>
    <div class="header-actions">
      <div class="range-selector" aria-label="Usage date range">
        {#each usageRangeOptions as option (option.value)}
          <button
            type="button"
            class:active={usageState.range === option.value}
            aria-pressed={usageState.range === option.value}
            disabled={usageState.historyLoading}
            onclick={() => void selectUsageRange(option.value)}
          >{option.label}</button>
        {/each}
      </div>
      <button
        class="refresh"
        type="button"
        onclick={() => void refreshUsageHistory()}
        disabled={usageState.historyLoading || usageState.historyRefreshing}
      >
        {#if usageState.historyRefreshing || usageState.historyLoading}
          <WorkingSpinner size={14} />{usageState.historyRefreshing ? 'Refreshing…' : 'Loading…'}
        {:else}
          <RefreshCw size={14} aria-hidden="true" />Refresh
        {/if}
      </button>
      <button
        class="close"
        type="button"
        aria-label="Close Stats and Usage"
        data-testid="usage-workspace-close"
        onclick={onClose}
      >
        <X size={17} aria-hidden="true" />
      </button>
    </div>
  </header>

  {#if usageState.historyGapNote}
    <p class="gap-banner" data-testid="usage-history-gap-note">
      Showing live .NET Engine usage records. Historical transcript index: {usageState.historyGapNote}
    </p>
  {/if}

  {#if usageState.activeSessionUsage}
    {@const live = usageState.activeSessionUsage}
    <div class="active-session-bar" data-testid="usage-workspace-active-session">
      <span><strong>Active session ({live.label})</strong></span>
      <span>
        {visibleTokens(live.totalTokens)} tokens ({visibleTokens(live.inputTokens)} in /
        {visibleTokens(live.outputTokens)} out / {visibleTokens(live.cachedTokens)} cached)
      </span>
      <span>
        {costLabel(live.costMicros)} · {live.toolCalls} tool calls · {live.mcpCalls} MCP calls
      </span>
    </div>
  {/if}

  {#if usageState.summary}
    <div class="overview-grid">
      <section class="cost-panel" aria-labelledby="cost-title">
        <div class="donut-wrap">
          <svg
            class="donut"
            viewBox="0 0 100 100"
            role="img"
            aria-label={`Estimated cost ${costLabel(estimatedCost.estimateMicros)}${unpricedLabel(estimatedCost) ? `, ${unpricedLabel(estimatedCost)}` : ''}`}
          >
            <circle class="donut-track" cx="50" cy="50" r={donutRadius}></circle>
            {#each providerNames as provider, index (provider)}
              <circle
                class="donut-segment"
                style:stroke={seriesColor(index)}
                cx="50"
                cy="50"
                r={donutRadius}
                stroke-dasharray={`${donutLength(provider)} ${donutCircumference}`}
                stroke-dashoffset={donutOffsetAt(index)}
              ></circle>
            {/each}
          </svg>
          <div class="donut-total">
            <span>Estimated</span>
            <strong>{costLabel(estimatedCost.estimateMicros)}</strong>
            {#if unpricedLabel(estimatedCost)}
              <small class="unpriced-note">{unpricedLabel(estimatedCost)}</small>
            {/if}
          </div>
        </div>
        <div class="cost-copy">
          <div>
            <h3 id="cost-title">Cost by provider</h3>
            <p class="muted">{usageRangeLabel(usageState.range)} at recorded / published rates.</p>
          </div>
          <div class="cost-legend">
            {#each providerNames as provider, index (provider)}
              {@const card = selectedProviderCard(provider)}
              {@const estimate = selectedProviderEstimate(provider)}
              <div>
                <i style:background={seriesColor(index)}></i>
                <span>{providerTitle(provider)}</span>
                <strong>{costLabel(estimate.estimateMicros)}</strong>
                <small>
                  {visibleTokens(card?.totalTokens ?? 0)} tokens{unpricedLabel(estimate)
                    ? ` · ${unpricedLabel(estimate)}`
                    : ''}
                </small>
              </div>
            {/each}
          </div>
        </div>
      </section>

      <div class="metric-grid" aria-label={`${usageRangeLabel(usageState.range)} summary`}>
        <article>
          <span>Total tokens</span>
          <strong>{visibleTokens(totalTokens)}</strong>
          <small>{integerFormat.format(totalTokens)} recorded</small>
        </article>
        <article>
          <span>Active days</span>
          <strong>{integerFormat.format(usageState.summary.activeDays)}</strong>
          <small>{usageRangeLabel(usageState.range)}</small>
        </article>
        <article>
          <span>Sessions</span>
          <strong>{visibleTokens(usageState.summary.sessionCount)}</strong>
          <small>{integerFormat.format(usageState.summary.turnCount)} turns</small>
        </article>
        <article>
          <span>Cache share</span>
          <strong>{cacheShare}%</strong>
          <small>
            {visibleTokens(
              usageState.summary.cacheReadTokens + usageState.summary.cacheWriteTokens
            )} cached
          </small>
        </article>
      </div>
    </div>

    <div class="analytics-grid">
      <section class="panel intensity-panel" aria-labelledby="daily-intensity-title">
        <div class="panel-heading">
          <div>
            <h3 id="daily-intensity-title">Six-week activity</h3>
            <p class="muted">A full 7-row × 6-week token map.</p>
          </div>
          {#if bestDay}<span class="quiet-label">Best: {formatDay(bestDay)}</span>{/if}
        </div>
        <div class="heatmap-stage">
          <div class="heatmap" role="img" aria-label="Daily token intensity across six weeks">
            {#each heatmapDays as day (day.day)}
              <span
                class={`level-${day.intensity}`}
                title={`${formatDay(day.day)} · ${visibleTokens(day.totalTokens)} tokens`}
              ></span>
            {/each}
          </div>
        </div>
        <div class="heatmap-footer">
          <span>{heatmapDays[0] ? formatDay(heatmapDays[0].day) : 'No data'}</span>
          <span class="heat-scale">
            Less <i class="level-0"></i><i class="level-1"></i><i class="level-2"></i><i class="level-3"></i><i class="level-4"></i> More
          </span>
          <span>{heatmapDays.at(-1) ? formatDay(heatmapDays.at(-1)!.day) : ''}</span>
        </div>
      </section>

      <section class="panel token-panel" aria-labelledby="token-mix-title">
        <div class="panel-heading">
          <div>
            <h3 id="token-mix-title">Token mix</h3>
            <p class="muted">New input, output, and cached context.</p>
          </div>
        </div>
        <div class="mix-total"><strong>{visibleTokens(totalTokens)}</strong><span>tokens</span></div>
        <div class="mix-bar" aria-label="Token type share">
          <i class="input" style={`width: ${mixWidth(usageState.summary.inputTokens)}%`}></i>
          <i class="output" style={`width: ${mixWidth(usageState.summary.outputTokens)}%`}></i>
          <i
            class="cache"
            style={`width: ${mixWidth(usageState.summary.cacheReadTokens + usageState.summary.cacheWriteTokens)}%`}
          ></i>
        </div>
        <div class="mix-legend">
          <span>
            <i class="dot input"></i><b>New input</b>
            <strong>{visibleTokens(usageState.summary.inputTokens)}</strong>
          </span>
          <span>
            <i class="dot output"></i><b>Output</b>
            <strong>{visibleTokens(usageState.summary.outputTokens)}</strong>
          </span>
          <span>
            <i class="dot cache"></i><b>Cache</b>
            <strong>
              {visibleTokens(
                usageState.summary.cacheReadTokens + usageState.summary.cacheWriteTokens
              )}
            </strong>
          </span>
        </div>
      </section>
    </div>

    <UsageProviderDetailGrid
      {providerNames}
      {displayMode}
      seriesColors={SERIES_COLORS}
      {onToggleDisplayMode}
    />

    <p class="estimate-note">
      Costs are estimates, not billing totals ·
      {USAGE_COST_RATE_VERSION.replace('published-api-rates-', 'rates updated ')}
    </p>
  {:else}
    <div class="empty">
      <strong>
        {usageState.error ? 'Usage history is unavailable' : 'Loading usage analytics…'}
      </strong>
      <p>{usageState.error ?? 'Refresh to read Engine usage and local history.'}</p>
    </div>
  {/if}
</section>

<style>
  .workspace { display: grid; gap: 14px; max-height: min(90vh, 920px); overflow-y: auto; padding: 20px; color: var(--color-text); background: var(--color-surface); }
  h2, h3, p { margin: 0; }
  h2 { font-size: 1.42rem; line-height: 1.2; letter-spacing: -0.028em; }
  h3 { font-size: 0.88rem; line-height: 1.35; }
  button { border: 0; font: inherit; cursor: pointer; }
  .muted, small { color: var(--color-text-2); }
  .muted { font-size: 0.76rem; line-height: 1.45; }
  .workspace-header { position: sticky; top: -20px; z-index: 5; display: flex; justify-content: space-between; gap: 16px; margin: -20px -20px 0; padding: 18px 20px 14px; background: color-mix(in srgb, var(--color-surface) 94%, transparent); backdrop-filter: blur(10px); }
  .title-block { display: grid; gap: 3px; }
  .eyebrow { color: var(--color-text-3); font-size: 0.75rem; font-weight: 680; letter-spacing: 0.085em; text-transform: uppercase; }
  .header-actions, .panel-heading { display: flex; justify-content: space-between; align-items: flex-start; gap: 12px; }
  .header-actions { align-items: center; }
  .range-selector { display: flex; gap: 2px; padding: 3px; border-radius: var(--radius-md, 9px); background: color-mix(in srgb, var(--color-bg) 68%, var(--color-surface)); }
  .range-selector button, .refresh, .close { min-height: 30px; border-radius: var(--radius-sm, 7px); padding: 5px 10px; color: var(--color-text-2); background: transparent; }
  .range-selector button:hover:not(:disabled), .refresh:hover:not(:disabled), .close:hover:not(:disabled) { color: var(--color-text); background: var(--color-hover); }
  .range-selector button.active { color: var(--color-text); background: var(--color-elevated); }
  .refresh { display: inline-flex; align-items: center; gap: 6px; background: color-mix(in srgb, var(--color-elevated) 72%, transparent); }
  .close { display: grid; width: 30px; padding: 0; place-items: center; }
  button:focus-visible { outline: none; box-shadow: var(--focus-ring); }
  button:disabled { cursor: not-allowed; opacity: 0.52; }
  .gap-banner { padding: 8px 12px; border: 1px solid var(--color-border); border-radius: var(--radius-sm); background: color-mix(in srgb, var(--color-elevated) 60%, transparent); color: var(--color-text-2); font-size: 12px; }
  .active-session-bar { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 8px 16px; padding: 9px 12px; border: 1px solid color-mix(in srgb, var(--color-accent) 30%, var(--color-border)); border-radius: var(--radius-sm); background: color-mix(in srgb, var(--color-accent) 8%, var(--color-elevated)); font-size: 12px; font-variant-numeric: tabular-nums; }
  .overview-grid { display: grid; grid-template-columns: minmax(420px, 1.15fr) minmax(360px, 1fr); gap: 10px; }
  .cost-panel, .panel { border: 1px solid color-mix(in srgb, var(--color-border) 36%, transparent); border-radius: var(--radius-lg, 12px); background: color-mix(in srgb, var(--color-elevated) 38%, var(--color-surface)); }
  .cost-panel { display: grid; grid-template-columns: 136px 1fr; gap: 18px; align-items: center; padding: 15px; }
  .donut-wrap { position: relative; width: 126px; height: 126px; }
  .donut { width: 100%; height: 100%; transform: rotate(-90deg); overflow: visible; }
  .donut circle { fill: none; stroke-width: 10; }
  .donut-track { stroke: color-mix(in srgb, var(--color-border) 38%, transparent); }
  .donut-segment { stroke-linecap: butt; transition: stroke-dasharray 180ms ease; }
  .donut-total { position: absolute; inset: 0; display: grid; max-width: 92px; margin: auto; place-content: center; text-align: center; }
  .donut-total span { color: var(--color-text-3); font-size: 0.75rem; }
  .donut-total strong { font-size: 0.94rem; font-variant-numeric: tabular-nums; }
  .unpriced-note { color: var(--color-text-3); font-size: 0.75rem; font-weight: 500; line-height: 1.25; }
  .cost-copy { display: grid; gap: 13px; }
  .cost-copy > div:first-child { display: grid; gap: 3px; }
  .cost-legend { display: grid; gap: 8px; }
  .cost-legend > div { display: grid; grid-template-columns: 9px 1fr auto; gap: 2px 8px; align-items: center; font-size: 0.76rem; }
  .cost-legend i { grid-row: span 2; width: 8px; height: 8px; border-radius: 2px; }
  .cost-legend strong { font-variant-numeric: tabular-nums; }
  .cost-legend small { grid-column: 2 / -1; font-size: 0.75rem; }
  .metric-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
  .metric-grid article { display: grid; align-content: center; gap: 3px; min-width: 0; padding: 13px 14px; border-radius: var(--radius-md, 10px); background: color-mix(in srgb, var(--color-elevated) 56%, var(--color-surface)); }
  .metric-grid span, .metric-grid small { color: var(--color-text-2); font-size: 0.75rem; }
  .metric-grid strong { font-size: clamp(1.25rem, 2.2vw, 1.7rem); font-variant-numeric: tabular-nums; line-height: 1.1; letter-spacing: -0.035em; white-space: nowrap; }
  .analytics-grid { display: grid; grid-template-columns: minmax(420px, 1.35fr) minmax(300px, 0.85fr); gap: 10px; }
  .panel { display: grid; gap: 13px; padding: 15px; }
  .panel-heading > div { display: grid; gap: 3px; }
  .quiet-label { color: var(--color-text-3); font-size: 0.75rem; white-space: nowrap; }
  .heatmap-stage { display: flex; align-items: center; min-height: 120px; padding: 6px 4px; }
  .heatmap { display: grid; grid-template-columns: repeat(6, 14px); grid-template-rows: repeat(7, 14px); grid-auto-flow: column; gap: 4px; flex: 0 0 auto; }
  .heatmap > span, .heat-scale i { display: block; width: 14px; height: 14px; border-radius: 3px; }
  .level-0 { background: color-mix(in srgb, var(--color-border) 26%, transparent); }
  .level-1 { background: color-mix(in srgb, var(--color-accent) 20%, var(--color-elevated)); }
  .level-2 { background: color-mix(in srgb, var(--color-accent) 40%, var(--color-elevated)); }
  .level-3 { background: color-mix(in srgb, var(--color-accent) 68%, var(--color-elevated)); }
  .level-4 { background: var(--color-accent); }
  .heatmap-footer { display: grid; grid-template-columns: 1fr auto 1fr; gap: 10px; align-items: center; color: var(--color-text-3); font-size: 0.75rem; }
  .heatmap-footer > span:last-child { text-align: right; }
  .heat-scale { display: inline-flex; align-items: center; gap: 4px; }
  .heat-scale i { width: 8px; height: 8px; border-radius: 2px; }
  .token-panel { grid-template-rows: auto 1fr auto auto; }
  .mix-total { display: flex; align-items: baseline; gap: 7px; padding-top: 7px; }
  .mix-total strong { font-size: 1.55rem; font-variant-numeric: tabular-nums; letter-spacing: -0.03em; }
  .mix-total span { color: var(--color-text-2); font-size: 0.75rem; }
  .mix-bar { display: flex; height: 7px; overflow: hidden; border-radius: 999px; background: color-mix(in srgb, var(--color-border) 32%, transparent); }
  .mix-bar i { display: block; height: 100%; min-width: 0; }
  .input { background: var(--color-accent); }
  .output { background: var(--color-live); }
  .cache { background: var(--color-attention); }
  .mix-legend { display: grid; gap: 7px; }
  .mix-legend > span { display: grid; grid-template-columns: 9px 1fr auto; gap: 7px; align-items: center; color: var(--color-text-2); font-size: 0.75rem; }
  .mix-legend b { font-weight: 500; }
  .mix-legend strong { color: var(--color-text); font-variant-numeric: tabular-nums; }
  .dot { width: 8px; height: 8px; border-radius: 2px; }
  .estimate-note { color: var(--color-text-3); font-size: 0.75rem; text-align: right; }
  .empty { display: grid; min-height: 320px; place-content: center; gap: 5px; color: var(--color-text-2); text-align: center; }
  .empty strong { color: var(--color-text); }
  .empty p { font-size: 0.76rem; }
  @media (max-width: 900px) { .overview-grid, .analytics-grid { grid-template-columns: 1fr; } }
</style>

import assert from 'node:assert/strict';
import test from 'node:test';

import { estimateUsageCostMicros, usageRatesForModel } from './usageCostModel.ts';
import {
  aggregateEngineUsageRecords,
  buildEngineSessionUsageSnapshot,
  parseEngineUsageRecord
} from './usageEngineAggregation.ts';

test('estimateUsageCostMicros matches dated model suffixes and computes unpriced share accurately', () => {
  assert.equal(usageRatesForModel('claude-sonnet-4-6-20260514')?.id, 'sonnet-4.6');
  assert.equal(usageRatesForModel('gpt-5.4-2026-08-01')?.id, 'gpt-5.4');
  assert.equal(usageRatesForModel('claude-sonnet-4-6-custom'), null);

  const mixed = estimateUsageCostMicros([
    {
      provider: 'alpha',
      model: 'gpt-5.4-2026-08-01',
      inputTokens: 1_000_000,
      outputTokens: 100_000,
      cacheReadTokens: 0,
      cacheWriteTokens: 0,
      reasoningTokens: 0
    },
    {
      provider: 'beta',
      model: 'unknown-local-model',
      inputTokens: 1_100_000,
      outputTokens: 0,
      cacheReadTokens: 0,
      cacheWriteTokens: 0,
      reasoningTokens: 0
    }
  ]);
  // 1M * $2.50 + 0.1M * $15.00 = $4.00 = 4_000_000 micros; 50% of tokens are unpriced.
  assert.equal(mixed.estimateMicros, 4_000_000);
  assert.equal(mixed.unpricedShare, 0.5);

  const allUnpriced = estimateUsageCostMicros([
    {
      provider: 'beta',
      model: 'unknown-local-model',
      inputTokens: 500,
      outputTokens: 200,
      cacheReadTokens: 0,
      cacheWriteTokens: 0,
      reasoningTokens: 0
    }
  ]);
  assert.equal(allUnpriced.estimateMicros, null);
  assert.equal(allUnpriced.unpricedShare, 1);
});

test('aggregateEngineUsageRecords windows live engine usage records across today, yesterday, and 30-days', () => {
  const now = new Date(2026, 10, 29, 14, 0, 0, 0);
  const todayMs = new Date(2026, 10, 29, 10, 30, 0, 0).getTime();
  const yesterdayMs = new Date(2026, 10, 28, 16, 0, 0, 0).getTime();
  const olderMs = new Date(2026, 10, 15, 9, 0, 0, 0).getTime();

  const sessions: Record<string, { provider: string; projectId: string }> = {
    's-1': { provider: 'alpha', projectId: 'p-1' },
    's-2': { provider: 'beta', projectId: 'p-1' }
  };

  const parsed = [
    parseEngineUsageRecord(
      'u-1',
      {
        sessionId: 's-1',
        runId: 'r-1',
        createdMs: todayMs,
        inputTokens: 1000,
        outputTokens: 500,
        cachedTokens: 200,
        costNanodollars: 250_000_000
      },
      (id) => sessions[id] ?? null
    ),
    parseEngineUsageRecord(
      'u-2',
      {
        sessionId: 's-2',
        createdMs: yesterdayMs,
        inputTokens: 400,
        outputTokens: 100,
        cachedTokens: 0,
        costNanodollars: 50_000_000
      },
      (id) => sessions[id] ?? null
    ),
    parseEngineUsageRecord(
      'u-3',
      {
        sessionId: 's-1',
        createdMs: olderMs,
        inputTokens: 300,
        outputTokens: 100,
        cachedTokens: 0,
        costNanodollars: null
      },
      (id) => sessions[id] ?? null
    ),
    parseEngineUsageRecord('invalid', { inputTokens: 99 }, () => null)
  ].filter((record) => record !== null);

  assert.equal(parsed.length, 3);

  const viewToday = aggregateEngineUsageRecords(parsed, 'today', now);
  // Engine inputTokens already includes cachedTokens (EngineFeed.Complete), so 1000 + 500 = 1500.
  assert.equal(viewToday.summary.totalTokens, 1500);
  assert.equal(viewToday.summary.estimatedCostMicros, 250_000);
  assert.equal(viewToday.providerRollups.today.length, 1);
  assert.equal(viewToday.providerRollups.yesterday.length, 1);
  assert.equal(viewToday.providerRollups['30-days'].length, 2);

  const viewMonth = aggregateEngineUsageRecords(parsed, '30-days', now);
  assert.equal(viewMonth.summary.totalTokens, 2400);
  assert.equal(viewMonth.summary.sessionCount, 2);
  assert.equal(viewMonth.summary.workflowCount, 1);
  assert.equal(viewMonth.summary.activeDays, 3);
});

test('aggregateEngineUsageRecords does not double-count cached input tokens across summary, provider, and daily rollups', () => {
  const now = new Date(2026, 10, 29, 14, 0, 0, 0);
  const todayMs = new Date(2026, 10, 29, 11, 0, 0, 0).getTime();

  const records = [
    parseEngineUsageRecord(
      'u-cached',
      {
        sessionId: 's-alpha',
        createdMs: todayMs,
        inputTokens: 1000,
        outputTokens: 500,
        cachedTokens: 200,
        costNanodollars: 100_000_000
      },
      () => ({ provider: 'alpha', projectId: 'p-1' })
    ),
    parseEngineUsageRecord(
      'u-uncached',
      {
        sessionId: 's-beta',
        createdMs: todayMs,
        inputTokens: 1000,
        outputTokens: 500,
        cachedTokens: 0,
        costNanodollars: 100_000_000
      },
      () => ({ provider: 'beta', projectId: 'p-1' })
    )
  ].filter((record) => record !== null);

  const view = aggregateEngineUsageRecords(records, 'today', now);

  // 1000 + 500 per provider = 3000 total (not 3200); cache share = 200 / 3000 = 7%.
  assert.equal(view.summary.totalTokens, 3000);
  assert.equal(view.summary.inputTokens, 1800);
  assert.equal(view.summary.outputTokens, 1000);
  assert.equal(view.summary.cacheReadTokens, 200);
  assert.equal(view.summary.cacheSharePercent, 7);

  const alpha = view.providerSummary.find((row) => row.provider === 'alpha');
  const beta = view.providerSummary.find((row) => row.provider === 'beta');
  assert.equal(alpha?.totalTokens, 1500);
  assert.equal(beta?.totalTokens, 1500);
  assert.equal(alpha?.rangeTotalTokens, 3000);
  assert.equal(alpha?.rangeSharePercent, 50);
  assert.equal(beta?.rangeSharePercent, 50);

  assert.equal(view.dailyTotals[0]?.totalTokens, 3000);
  assert.equal(view.dailyTotals[0]?.rangeMaxTokens, 3000);
  const alphaDay = view.providerDailyTotals.find((row) => row.provider === 'alpha');
  assert.equal(alphaDay?.totalTokens, 1500);

  // Active session snapshot (refreshActiveSessionUsage) must likewise total input + output only.
  const sessionSnapshot = buildEngineSessionUsageSnapshot(
    { sessionId: 's-alpha', label: 'Session Alpha', machine: null },
    {
      inputTokens: 1000,
      outputTokens: 500,
      cachedTokens: 200,
      costNanodollars: 100_000_000,
      toolCalls: 3,
      mcpCalls: 1
    },
    12345
  );
  assert.equal(sessionSnapshot.totalTokens, 1500);
  assert.equal(sessionSnapshot.inputTokens, 1000);
  assert.equal(sessionSnapshot.cachedTokens, 200);
  assert.equal(sessionSnapshot.costMicros, 100_000);
});

test('aggregateEngineUsageRecords computes provider and range unpriced percentages from cost-null records', () => {
  const now = new Date(2026, 10, 29, 14, 0, 0, 0);
  const todayMs = new Date(2026, 10, 29, 12, 0, 0, 0).getTime();

  const records = [
    // Provider alpha: 1000 tokens priced + 1000 tokens cost-null -> 50% unpriced.
    parseEngineUsageRecord(
      'u-a1',
      {
        sessionId: 's-a',
        createdMs: todayMs,
        inputTokens: 800,
        outputTokens: 200,
        cachedTokens: 300,
        costNanodollars: 200_000_000
      },
      () => ({ provider: 'alpha', projectId: 'p-1' })
    ),
    parseEngineUsageRecord(
      'u-a2',
      {
        sessionId: 's-a',
        createdMs: todayMs + 1000,
        inputTokens: 700,
        outputTokens: 300,
        cachedTokens: 0,
        costNanodollars: null
      },
      () => ({ provider: 'alpha', projectId: 'p-1' })
    ),
    // Provider beta: 2000 tokens all cost-null -> 100% unpriced.
    parseEngineUsageRecord(
      'u-b1',
      {
        sessionId: 's-b',
        createdMs: todayMs + 2000,
        inputTokens: 1500,
        outputTokens: 500,
        cachedTokens: 500,
        costNanodollars: null
      },
      () => ({ provider: 'beta', projectId: 'p-1' })
    )
  ].filter((record) => record !== null);

  const view = aggregateEngineUsageRecords(records, 'today', now);
  const alpha = view.providerSummary.find((row) => row.provider === 'alpha');
  const beta = view.providerSummary.find((row) => row.provider === 'beta');

  // Alpha has 1000 priced and 1000 unpriced tokens -> 50% unpriced.
  assert.equal(alpha?.estimatedCostMicros, 200_000);
  assert.equal(alpha?.unpricedPercent, 50);

  // Beta has only cost-null records -> null cost and 100% unpriced.
  assert.equal(beta?.estimatedCostMicros, null);
  assert.equal(beta?.unpricedPercent, 100);

  // Range has 4000 total tokens, of which 3000 are cost-null -> 75% unpriced across range.
  assert.equal(alpha?.rangeEstimatedCostMicros, 200_000);
  assert.equal(alpha?.rangeUnpricedPercent, 75);
  assert.equal(beta?.rangeUnpricedPercent, 75);
});

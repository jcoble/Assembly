import assert from 'node:assert/strict';
import test from 'node:test';

import { estimateUsageCostMicros, usageRatesForModel } from './usageCostModel.ts';
import {
  aggregateEngineUsageRecords,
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
  assert.equal(viewToday.summary.totalTokens, 1700);
  assert.equal(viewToday.summary.estimatedCostMicros, 250_000);
  assert.equal(viewToday.providerRollups.today.length, 1);
  assert.equal(viewToday.providerRollups.yesterday.length, 1);
  assert.equal(viewToday.providerRollups['30-days'].length, 2);

  const viewMonth = aggregateEngineUsageRecords(parsed, '30-days', now);
  assert.equal(viewMonth.summary.totalTokens, 2600);
  assert.equal(viewMonth.summary.sessionCount, 2);
  assert.equal(viewMonth.summary.workflowCount, 1);
  assert.equal(viewMonth.summary.activeDays, 3);
});

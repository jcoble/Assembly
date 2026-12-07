import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ProviderProvisionOpDto } from '@/shared/api';
import { evaluateDetectAdoptSettlement } from './detectedBannerSettlement.ts';
import type { UnifiedProviderEntry } from './unifiedProviders.ts';

function makeOp(overrides: Partial<ProviderProvisionOpDto> = {}): ProviderProvisionOpDto {
  return {
    opId: 'op-1',
    machine: 'local',
    provider: 'provider-alpha',
    component: 'all',
    kind: 'install',
    state: 'running',
    phase: 'downloading',
    stepIndex: 1,
    stepCount: 3,
    stepText: 'Installing adapter…',
    percent: 45,
    cancellable: true,
    updatedMs: 100,
    ...overrides
  };
}

function makeEntry(overrides: Partial<UnifiedProviderEntry> = {}): UnifiedProviderEntry {
  return {
    id: 'provider-alpha',
    name: 'Alpha AI',
    icon: 'alpha',
    provisioned: true,
    enabled: true,
    isCustom: false,
    isApiKey: false,
    hasKey: null,
    acpVersion: null,
    api: null,
    origin: null,
    supportsSignIn: true,
    supportsProxy: false,
    hasExternalAdapter: true,
    estimatedDownloadMb: null,
    keptConfigNote: null,
    cliBinaryName: 'alpha',
    homebrewCask: null,
    supportsHomebrew: false,
    hosts: [],
    models: [],
    summaryText: 'Installing',
    summaryTone: 'neutral',
    headerCta: null,
    needsApiKeyHost: null,
    needsSignInHost: null,
    defaultSignInHost: null,
    primaryCustomHost: null,
    hasDetectedHost: true,
    installing: false,
    brokenAction: false,
    aggregateOp: null,
    ...overrides
  };
}

test('evaluateDetectAdoptSettlement stays pending while adopt ops are running so banner is never prematurely dismissed', () => {
  const result = evaluateDetectAdoptSettlement({
    pendingProviderIds: ['provider-alpha'],
    pendingOpIds: ['op-1'],
    providers: [makeEntry({ installing: true })],
    opsById: { 'op-1': makeOp({ state: 'running' }) }
  });
  assert.deepEqual(result, { status: 'pending' });
});

test('evaluateDetectAdoptSettlement fails without dismissing banner on failed/cancelled op or rollback', () => {
  const failedOp = evaluateDetectAdoptSettlement({
    pendingProviderIds: ['provider-alpha'],
    pendingOpIds: ['op-1'],
    providers: [makeEntry({ provisioned: false, installing: false })],
    opsById: {
      'op-1': makeOp({
        state: 'failed',
        errorDetail: 'Adapter checksum mismatch',
        cancellable: false
      })
    }
  });
  assert.deepEqual(failedOp, {
    status: 'failed',
    errorMessage: 'Adapter checksum mismatch'
  });

  const cancelledOp = evaluateDetectAdoptSettlement({
    pendingProviderIds: ['provider-alpha'],
    pendingOpIds: ['op-1'],
    providers: [makeEntry({ provisioned: false, installing: false })],
    opsById: {
      'op-1': makeOp({
        state: 'cancelled',
        stepText: '',
        cancellable: false
      })
    }
  });
  assert.deepEqual(cancelledOp, {
    status: 'failed',
    errorMessage: 'Provider setup was cancelled.'
  });
});

test('evaluateDetectAdoptSettlement succeeds only when all tracked ops settle cleanly', () => {
  const result = evaluateDetectAdoptSettlement({
    pendingProviderIds: ['provider-alpha'],
    pendingOpIds: ['op-1'],
    providers: [makeEntry({ provisioned: true, installing: false })],
    opsById: { 'op-1': makeOp({ state: 'completed', percent: 100, cancellable: false }) }
  });
  assert.deepEqual(result, { status: 'succeeded' });
});

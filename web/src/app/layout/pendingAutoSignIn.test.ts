import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { UnifiedProviderEntry, UnifiedProviderHost } from '../../pages/settings/model/unifiedProviders.ts';
import { resolvePendingAutoSignIn } from './pendingAutoSignIn.ts';

function makeHost(overrides: Partial<UnifiedProviderHost> = {}): UnifiedProviderHost {
  return {
    machineName: 'local',
    engineMachine: 'local-engine-1',
    label: 'This computer',
    isLocal: true,
    connected: true,
    state: 'needs_sign_in',
    stateLabel: 'Needs sign-in',
    brokenKind: null,
    isInstalled: true,
    adapterLabel: '1.0.0',
    adapterVersion: '1.0.0',
    latestCliVersion: null,
    latestAdapterVersion: null,
    estimatedDownloadMb: null,
    pausedSync: false,
    reason: null,
    origin: null,
    acpVersion: null,
    cliVersion: '2.0.0',
    cliInstalledByAssembly: true,
    cliPath: '/usr/local/bin/tool',
    manager: 'assembly',
    isCustom: false,
    isApiKey: false,
    supportsSignIn: true,
    entityId: 'provider-alpha/',
    accountContext: 'default',
    record: null,
    hasKey: null,
    api: null,
    detection: null,
    op: null,
    ...overrides
  };
}

function makeEntry(overrides: Partial<UnifiedProviderEntry> = {}): UnifiedProviderEntry {
  const host = makeHost();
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
    hosts: [host],
    models: [],
    summaryText: 'Needs sign-in',
    summaryTone: 'attention',
    headerCta: { kind: 'signin', label: 'Sign in', host, primary: true },
    needsApiKeyHost: null,
    needsSignInHost: host,
    defaultSignInHost: host,
    primaryCustomHost: null,
    hasDetectedHost: false,
    installing: false,
    brokenAction: false,
    aggregateOp: null,
    ...overrides
  };
}

test('resolvePendingAutoSignIn waits while provisioning or checking and opens Sign-In even with Settings closed', () => {
  assert.deepEqual(resolvePendingAutoSignIn(null, []), { kind: 'noop' });
  assert.deepEqual(resolvePendingAutoSignIn('provider-alpha', []), { kind: 'wait' });
  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [makeEntry({ installing: true })]),
    { kind: 'wait' }
  );
  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [makeEntry({ provisioned: false })]),
    { kind: 'wait' }
  );
  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [
      makeEntry({ hosts: [makeHost({ state: 'checking' })] })
    ]),
    { kind: 'wait' }
  );

  const settled = resolvePendingAutoSignIn('provider-alpha', [makeEntry()]);
  assert.equal(settled.kind, 'open');
  if (settled.kind === 'open') {
    assert.equal(settled.provider, 'provider-alpha');
    assert.deepEqual(settled.target, {
      machine: 'local-engine-1',
      machineLabel: 'This computer',
      provider: 'provider-alpha',
      providerName: 'Alpha AI',
      providerTargetId: 'provider-alpha/',
      accountContext: 'default',
      icon: 'alpha'
    });
  }
});

test('resolvePendingAutoSignIn clears pending target when signed in or blocked by error', () => {
  const signedInHost = makeHost({ state: 'signed_in', stateLabel: 'Signed in' });
  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [
      makeEntry({ hosts: [signedInHost], needsSignInHost: null, headerCta: null })
    ]),
    { kind: 'clear', provider: 'provider-alpha' }
  );

  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [makeEntry({ brokenAction: true })]),
    { kind: 'clear', provider: 'provider-alpha' }
  );

  assert.deepEqual(
    resolvePendingAutoSignIn('provider-alpha', [
      makeEntry({
        aggregateOp: {
          stepText: 'Failed',
          percent: null,
          stepIndex: 1,
          stepCount: 1,
          cancellable: false,
          error: true,
          errorDetail: 'Network error',
          recoveryAction: 'retry',
          prereqCommand: null,
          machineNames: ['This computer'],
          opIds: ['op-1']
        }
      })
    ]),
    { kind: 'clear', provider: 'provider-alpha' }
  );
});

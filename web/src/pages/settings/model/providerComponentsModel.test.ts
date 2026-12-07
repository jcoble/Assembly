import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ProviderCatalogRecipeDto } from '@/shared/api';
import {
  describeCliComponentSubtext,
  hasNewerComponentVersion,
  isExternalCliManager
} from './providerComponentsModel.ts';
import { isDetectionCliOutdated } from './unifiedProviderHelpers.ts';
import { buildUnifiedProviders } from './unifiedProviders.ts';

const RECIPES: ProviderCatalogRecipeDto[] = [
  {
    id: 'provider-alpha',
    name: 'Alpha CLI',
    icon: 'alpha',
    sortOrder: 1,
    hasExternalAdapter: true,
    adapterKind: 'node_bundle_acp',
    adapterName: 'alpha-acp',
    cliBinaryName: 'alpha',
    homebrewCask: 'alpha-code',
    supportsHomebrew: true,
    supportsProxy: true,
    estimatedDownloadMb: 10
  },
  {
    id: 'provider-beta',
    name: 'Beta AI',
    icon: 'beta',
    sortOrder: 2,
    hasExternalAdapter: false,
    adapterKind: 'builtin_cli',
    cliBinaryName: 'beta',
    supportsProxy: false,
    estimatedDownloadMb: 0
  }
];

test('hasNewerComponentVersion prevents flagging newer local CLI as outdated', () => {
  assert.equal(hasNewerComponentVersion('2.1.0', '2.2.0'), false);
  assert.equal(hasNewerComponentVersion('2.1.0', 'v2.1.0'), false);
  assert.equal(hasNewerComponentVersion('2.2.0-rc.1', '2.2.0'), false);
  assert.equal(hasNewerComponentVersion('v2.2.0', '2.1.9'), true);
});

test('describeCliComponentSubtext shows brew upgrade --cask for Homebrew casks and brew upgrade for Cellar formulas', () => {
  assert.equal(isExternalCliManager('Homebrew'), true);
  assert.equal(isExternalCliManager('system'), true);
  assert.equal(isExternalCliManager('assembly'), false);

  assert.equal(
    describeCliComponentSubtext(
      { id: 'provider-alpha', cliBinaryName: 'alpha', homebrewCask: 'alpha-code', hasExternalAdapter: true },
      { manager: 'homebrew', cliPath: '/opt/homebrew/bin/alpha' }
    ),
    'Managed via Homebrew — run brew upgrade --cask alpha-code'
  );

  assert.equal(
    describeCliComponentSubtext(
      { id: 'provider-alpha', cliBinaryName: 'alpha', homebrewCask: null, hasExternalAdapter: true },
      { manager: 'homebrew', cliPath: '/opt/homebrew/Cellar/alpha/1.0/bin/alpha' }
    ),
    'Managed via Homebrew — run brew upgrade alpha'
  );
});

test('buildUnifiedProviders routes cli_outdated to update_component, guards newer SemVer, and branches region_blocked locally vs remotely', () => {
  // Newer local CLI is never falsely classified as cli_outdated even with stale healthCode/cliStatus.
  assert.equal(
    isDetectionCliOutdated({
      provider: 'provider-alpha',
      machine: 'local',
      cliStatus: 'outdated',
      cliVersion: '2.5.0',
      latestVersion: '2.4.0',
      adapterStatus: 'installed'
    }),
    false
  );

  const outdatedAndLocalBlocked = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [{ name: 'local', local: true }],
    records: [],
    agentsByMachine: { local: [{ id: 'provider-alpha', name: 'Alpha CLI', providerTargetId: 'provider-alpha/' }] },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    localMachineLabel: 'This Mac',
    catalogLoaded: true,
    catalogRecipes: RECIPES,
    policiesByProvider: {
      'provider-alpha': { provider: 'provider-alpha', provisioned: true, enabled: true, autoSyncRemotes: true },
      'provider-beta': { provider: 'provider-beta', provisioned: true, enabled: true, autoSyncRemotes: true }
    },
    detectionsByKey: {
      'local::provider-alpha': {
        provider: 'provider-alpha',
        machine: 'local',
        cliStatus: 'outdated',
        cliVersion: '1.0.0',
        latestVersion: '1.2.0',
        adapterStatus: 'installed',
        healthCode: 'cli_outdated'
      },
      'local::provider-beta': {
        provider: 'provider-beta',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '2.0.0',
        adapterStatus: 'builtin',
        regionBlocked: true,
        healthCode: 'region_blocked'
      }
    },
    opsByKey: {}
  });

  const alpha = outdatedAndLocalBlocked.find((e) => e.id === 'provider-alpha')!;
  assert.equal(alpha.headerCta?.kind, 'update_component');
  if (alpha.headerCta?.kind === 'update_component') {
    assert.equal(alpha.headerCta.component, 'cli');
  }
  assert.equal(alpha.homebrewCask, 'alpha-code');
  assert.equal(alpha.supportsHomebrew, true);

  // Local region_blocked offers local VPN guidance (`region_help`), never US Proxy modal/drawer.
  const betaLocal = outdatedAndLocalBlocked.find((e) => e.id === 'provider-beta')!;
  assert.equal(betaLocal.headerCta?.kind, 'region_help');
  assert.match(betaLocal.summaryText, /US VPN or Tailscale exit node/);

  // Remote region_blocked with supportsProxy=true offers `enable_proxy`.
  const remoteBlocked = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [
      { name: 'local', local: true },
      { name: 'eu-vps', local: false, kind: 'ssh', connected: true, reachable: true, engine: 'eng-eu' }
    ],
    records: [],
    agentsByMachine: { local: [], 'eu-vps': [] },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    catalogLoaded: true,
    catalogRecipes: [RECIPES[0]],
    policiesByProvider: {
      'provider-alpha': { provider: 'provider-alpha', provisioned: true, enabled: true, autoSyncRemotes: true }
    },
    detectionsByKey: {
      'local::provider-alpha': {
        provider: 'provider-alpha',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '1.2.0',
        adapterStatus: 'installed'
      },
      'eu-vps::provider-alpha': {
        provider: 'provider-alpha',
        machine: 'eu-vps',
        cliStatus: 'installed',
        cliVersion: '1.2.0',
        adapterStatus: 'installed',
        regionBlocked: true,
        healthCode: 'region_blocked'
      }
    },
    opsByKey: {}
  });
  assert.equal(remoteBlocked[0].headerCta?.kind, 'enable_proxy');
});

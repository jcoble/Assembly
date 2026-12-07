import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ProviderRecord } from '@/entities/provider';
import type { ProviderCatalogRecipeDto } from '@/shared/api';
import { reservedProviderIdsFromRecipes } from '../../../entities/provider/model/providerOpsModel.ts';
import { validateReservedProviderId } from './customProviderForm.ts';
import { buildUnifiedProviders } from './unifiedProviders.ts';

const RECIPES: ProviderCatalogRecipeDto[] = [
  { id: 'claude', name: 'Claude Code', icon: 'claude', sortOrder: 1, hasExternalAdapter: true, adapterKind: 'node_bundle_acp', adapterName: '@agentclientprotocol/claude-agent-acp', cliBinaryName: 'claude', estimatedDownloadMb: 18 },
  { id: 'codex', name: 'Codex', icon: 'codex', sortOrder: 2, hasExternalAdapter: true, adapterKind: 'node_bundle_acp', adapterName: '@agentclientprotocol/codex-acp', cliBinaryName: 'codex', estimatedDownloadMb: 16 },
  { id: 'antigravity', name: 'Antigravity', icon: 'antigravity', sortOrder: 3, hasExternalAdapter: false, adapterKind: 'builtin_cli', cliBinaryName: 'agy', estimatedDownloadMb: 0 }
];

function makeRecord(overrides: Partial<ProviderRecord>): ProviderRecord {
  return {
    entityId: 'claude/',
    machine: 'local-1',
    id: 'claude',
    displayName: 'Claude Code',
    authState: 'signed_in',
    installation: 'installed',
    installed: true,
    adapter: '@agentclientprotocol/claude-agent-acp',
    adapterVersion: '1.0.0',
    models: [],
    methods: [],
    reason: null,
    checkedMs: 1000,
    icon: 'claude',
    accountContext: '',
    version: 1,
    facts: null,
    raw: {},
    ...overrides
  };
}

test('cold boot renders all catalog recipes as unprovisioned sorted after detected/provisioned, and avoids error on missing remote', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [
      { name: 'local', local: true },
      { name: 'Workbox test', local: false, kind: 'ssh', connected: true, reachable: true, engine: 'eng-wb' }
    ],
    records: [makeRecord({})],
    agentsByMachine: {
      local: [{ id: 'claude', name: 'Claude Code', providerTargetId: 'claude/' }],
      'Workbox test': []
    },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    localMachineLabel: 'This computer',
    catalogLoaded: true,
    catalogRecipes: RECIPES,
    policiesByProvider: {
      claude: { provider: 'claude', provisioned: true, enabled: true, autoSyncRemotes: true },
      codex: { provider: 'codex', provisioned: false, enabled: false, autoSyncRemotes: true },
      antigravity: { provider: 'antigravity', provisioned: false, enabled: false, autoSyncRemotes: true }
    },
    detectionsByKey: {
      'local::antigravity': {
        provider: 'antigravity',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '1.2.0',
        adapterStatus: 'builtin'
      }
    },
    opsByKey: {}
  });

  // Sorting order: provisioned (claude) -> detected (antigravity) -> unprovisioned (codex)
  assert.deepEqual(
    entries.map((e) => e.id),
    ['claude', 'antigravity', 'codex']
  );

  // Remote missing on provisioned Claude shows not_installed (NOT 'error') and offers Install on Workbox test.
  const claude = entries[0];
  assert.equal(claude.provisioned, true);
  assert.equal(claude.hosts[0].label, 'This computer');
  assert.equal(claude.hosts[0].cliInstalledByAssembly, false);
  assert.equal(claude.hosts[1].state, 'not_installed');
  assert.equal(claude.hosts[1].isInstalled, false);
  assert.equal(claude.hosts[1].adapterLabel, null);
  assert.equal(claude.headerCta?.kind, 'install_remote');
  if (claude.headerCta?.kind === 'install_remote') {
    assert.deepEqual(claude.headerCta.missingMachines, ['Workbox test']);
  }

  // Detected Antigravity stays unprovisioned until user confirms and clears adapterLabel.
  const agy = entries[1];
  assert.equal(agy.provisioned, false);
  assert.equal(agy.hasDetectedHost, true);
  assert.equal(agy.hosts[0].state, 'detected');
  assert.equal(agy.hosts[0].adapterLabel, null);

  // Unprovisioned Codex renders cleanly without false errors.
  const codex = entries[2];
  assert.equal(codex.provisioned, false);
  assert.equal(codex.hosts[0].state, 'not_installed');
});

test('header CTA hides Sign in when a host is broken and skips paused_sync remotes', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [
      { name: 'local', local: true },
      { name: 'Paused box', local: false, kind: 'ssh', connected: true, reachable: true, engine: 'eng-p' }
    ],
    records: [
      makeRecord({
        authState: 'needs_sign_in',
        methods: [{ methodId: 'oauth', name: 'Browser', kind: 'oauth' }]
      })
    ],
    agentsByMachine: {
      local: [{ id: 'claude', name: 'Claude Code', providerTargetId: 'claude/' }],
      'Paused box': []
    },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    localMachineLabel: 'This Mac',
    catalogLoaded: true,
    catalogRecipes: [RECIPES[0]],
    policiesByProvider: {
      claude: {
        provider: 'claude',
        provisioned: true,
        enabled: true,
        autoSyncRemotes: true,
        pausedMachines: ['Paused box']
      }
    },
    detectionsByKey: {
      'local::claude': {
        provider: 'claude',
        machine: 'local',
        cliStatus: 'missing',
        adapterStatus: 'installed',
        healthCode: 'cli_missing'
      }
    },
    opsByKey: {}
  });

  const claude = entries[0];
  assert.equal(claude.hosts[0].state, 'cli_missing');
  assert.equal(claude.hosts[0].isInstalled, true);
  assert.equal(claude.brokenAction, true);
  assert.equal(claude.headerCta?.kind, 'repair');
  assert.equal(claude.hosts[1].state, 'paused_sync');
  assert.equal(claude.hosts[1].adapterLabel, null);
});

test('validateReservedProviderId rejects catalog-driven built-in slugs and allows unique custom IDs', () => {
  const reserved = reservedProviderIdsFromRecipes(RECIPES);
  assert.match(validateReservedProviderId('claude', reserved) ?? '', /reserved built-in/);
  assert.match(validateReservedProviderId(' CODEX ', reserved) ?? '', /reserved built-in/);
  assert.equal(validateReservedProviderId('my-claude-proxy', reserved), null);
});

test('rolled-back unprovisioned detected provider keeps Retry/Dismiss error strip and returns to Detected banner', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [{ name: 'local', local: true }],
    records: [],
    agentsByMachine: { local: [] },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    localMachineLabel: 'This computer',
    catalogLoaded: true,
    catalogRecipes: [RECIPES[0]],
    policiesByProvider: {
      claude: { provider: 'claude', provisioned: false, enabled: false, autoSyncRemotes: true }
    },
    detectionsByKey: {
      'local::claude': {
        provider: 'claude',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '2.1.0',
        adapterStatus: 'missing'
      }
    },
    opsByKey: {
      'local::claude': {
        opId: 'op-rollback',
        machine: 'local',
        provider: 'claude',
        component: 'adapter',
        kind: 'install',
        state: 'failed',
        phase: 'downloading',
        stepIndex: 2,
        stepCount: 3,
        stepText: 'Download failed',
        percent: 50,
        cancellable: false,
        errorDetail: 'Network unreachable',
        recoveryAction: 'retry',
        updatedMs: 200
      }
    }
  });

  const claude = entries[0];
  assert.equal(claude.provisioned, false);
  assert.equal(claude.installing, false);
  assert.equal(claude.hasDetectedHost, true);
  assert.equal(claude.brokenAction, false);
  assert.equal(claude.headerCta, null);
  assert.equal(claude.aggregateOp?.error, true);
  assert.equal(claude.aggregateOp?.errorDetail, 'Network unreachable');
});

test('failed host op uses crisp short chip label instead of long error sentence', () => {
  const longDetail =
    'Codex CLI at /Users/blackcolours/Library/pnpm/codex is managed outside Assembly; update it manually or reinstall it from Settings.';
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-engine',
    machines: [{ name: '', local: true, kind: 'local', connected: true, reachable: true }],
    records: [],
    agentsByMachine: { local: [] },
    localInstalledAdapters: {},
    disabledIds: new Set(),
    catalogLoaded: true,
    catalogRecipes: RECIPES,
    policiesByProvider: {
      codex: { provider: 'codex', provisioned: true, enabled: true, autoSyncRemotes: true }
    },
    opsByKey: {
      'local::codex': {
        opId: 'op-ext',
        machine: 'local',
        provider: 'codex',
        component: 'cli',
        kind: 'update',
        state: 'failed',
        phase: 'cli',
        stepIndex: 1,
        stepCount: 2,
        stepText: longDetail,
        percent: null,
        cancellable: false,
        errorCode: 'external_managed',
        errorDetail: longDetail,
        recoveryAction: 'external_managed',
        updatedMs: 300
      }
    }
  });

  const codex = entries.find((e) => e.id === 'codex')!;
  assert.equal(codex.hosts[0].state, 'error');
  assert.equal(codex.hosts[0].stateLabel, 'External CLI');
  assert.equal(codex.aggregateOp?.errorDetail, longDetail);
});

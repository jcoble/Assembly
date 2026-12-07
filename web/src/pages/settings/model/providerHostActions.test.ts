import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  executeProviderHeaderCta,
  findProxyEligibleFailedHost,
  isHostSignedIn,
  regionBlockedGuidance,
  signOutProviderHosts,
  signedInHostsForEntry
} from './providerHostActions.ts';
import type { UnifiedProviderEntry, UnifiedProviderHost } from './unifiedProviders.ts';

function makeHost(overrides: Partial<UnifiedProviderHost> = {}): UnifiedProviderHost {
  return {
    machineName: 'local',
    engineMachine: 'local-engine-1',
    label: 'This computer',
    isLocal: true,
    connected: true,
    state: 'signed_in',
    stateLabel: 'Signed in',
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
    accountContext: '',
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
    supportsProxy: true,
    hasExternalAdapter: true,
    estimatedDownloadMb: null,
    keptConfigNote: null,
    cliBinaryName: 'alpha',
    homebrewCask: null,
    supportsHomebrew: false,
    hosts: [host],
    models: [],
    summaryText: 'Signed in',
    summaryTone: 'good',
    headerCta: null,
    needsApiKeyHost: null,
    needsSignInHost: null,
    defaultSignInHost: host,
    primaryCustomHost: null,
    hasDetectedHost: false,
    installing: false,
    brokenAction: false,
    aggregateOp: null,
    ...overrides
  };
}

test('executeProviderHeaderCta routes cli_outdated through updateComponent and preserves deferral notes', async () => {
  const calls: string[] = [];
  const entry = makeEntry({
    headerCta: {
      kind: 'update_component',
      label: 'Update CLI',
      machineName: 'workbox',
      component: 'cli'
    }
  });

  const deferred = await executeProviderHeaderCta(entry, {
    install: async () => {
      calls.push('install');
    },
    updateComponent: async (args) => {
      calls.push(`update:${args.machine}:${args.provider}:${args.component}`);
      return {
        opId: '',
        started: false,
        deferred: true,
        deferReason: 'Deferred while 2 active sessions are running.'
      };
    },
    detectNow: async () => {
      calls.push('detectNow');
    }
  });

  assert.deepEqual(calls, ['update:workbox:provider-alpha:cli']);
  assert.deepEqual(deferred, {
    handled: true,
    statusNote: 'Deferred while 2 active sessions are running.'
  });
});

test('executeProviderHeaderCta handles repair, reset_custom_path, and region_help re-checks cleanly', async () => {
  const calls: string[] = [];
  const transport = {
    install: async (args: {
      machine: string;
      provider: string;
      component?: string;
      forceRepair?: boolean;
      resetCustomPath?: boolean;
    }) => {
      calls.push(
        `install:${args.machine}:${args.component ?? 'none'}:repair=${Boolean(args.forceRepair)}:reset=${Boolean(args.resetCustomPath)}`
      );
    },
    updateComponent: async () => ({ opId: 'op-1', started: true }),
    detectNow: async (machine: string, provider?: string) => {
      calls.push(`detectNow:${machine || 'local'}:${provider ?? ''}`);
    },
    checkProvider: async (args: { entityId: string; machine: string }) => {
      calls.push(`check:${args.machine}:${args.entityId}`);
    }
  };

  await executeProviderHeaderCta(
    makeEntry({
      headerCta: {
        kind: 'repair',
        label: 'Repair',
        machineName: 'local',
        component: 'adapter',
        tone: 'bad'
      }
    }),
    transport
  );
  await executeProviderHeaderCta(
    makeEntry({
      headerCta: {
        kind: 'reset_custom_path',
        label: 'Reset to auto-detect',
        machineName: 'local'
      }
    }),
    transport
  );
  await executeProviderHeaderCta(
    makeEntry({
      hosts: [
        makeHost({
          machineName: 'local',
          isLocal: true,
          engineMachine: 'local-engine-1',
          entityId: 'provider-alpha/',
          state: 'region_blocked'
        })
      ],
      headerCta: {
        kind: 'region_help',
        label: 'Re-check',
        machineName: 'local',
        isLocal: true
      }
    }),
    transport
  );

  assert.deepEqual(calls, [
    'install:local:adapter:repair=true:reset=false',
    'install:local:none:repair=false:reset=true',
    'detectNow:local:provider-alpha',
    'check:local-engine-1:provider-alpha/'
  ]);
});

test('signOutProviderHosts sends engineMachine + entityId to signOutProvider, refreshes detection, and surfaces failures', async () => {
  const calls: string[] = [];
  const localHost = makeHost({
    machineName: 'local',
    engineMachine: 'local-engine-1',
    entityId: 'provider-alpha/'
  });
  const remoteHost = makeHost({
    machineName: 'Workbox',
    isLocal: false,
    engineMachine: 'remote-engine-42',
    entityId: 'provider-alpha/acct-1',
    state: 'ready',
    record: {
      entityId: 'provider-alpha/acct-1',
      machine: 'remote-engine-42',
      id: 'provider-alpha',
      displayName: 'Alpha AI',
      authState: 'signed_in',
      installation: 'installed',
      installed: true,
      adapter: null,
      adapterVersion: null,
      models: [],
      methods: [],
      reason: null,
      checkedMs: 10,
      icon: null,
      accountContext: 'acct-1',
      version: 1,
      facts: null,
      raw: {}
    }
  });

  const entry = makeEntry({ hosts: [localHost, remoteHost] });
  const signedIn = signedInHostsForEntry(entry);
  assert.equal(signedIn.length, 2);
  assert.equal(isHostSignedIn(remoteHost), true);

  await signOutProviderHosts('provider-alpha', signedIn, {
    signOutProvider: async ({ targetId, machine }) => {
      calls.push(`signOut:${machine}:${targetId}`);
      return { signedOut: true };
    },
    detectNow: async (machine, provider) => {
      calls.push(`detect:${machine || 'local'}:${provider}`);
    },
    notifyProvidersChanged: () => {
      calls.push('notify');
    }
  });

  assert.deepEqual(calls, [
    'signOut:local-engine-1:provider-alpha/',
    'detect:local:provider-alpha',
    'signOut:remote-engine-42:provider-alpha/acct-1',
    'detect:Workbox:provider-alpha',
    'notify'
  ]);

  await assert.rejects(
    () =>
      signOutProviderHosts('provider-alpha', [localHost], {
        signOutProvider: async () => ({ signedOut: false })
      }),
    /did not complete/
  );
});

test('regionBlockedGuidance and findProxyEligibleFailedHost separate local VPN vs remote US proxy CTAs', () => {
  const localHost = makeHost({ isLocal: true, label: 'This Mac', state: 'region_blocked' });
  const remoteHost = makeHost({
    machineName: 'eu-vps',
    isLocal: false,
    label: 'eu-vps',
    state: 'region_blocked',
    op: {
      opId: 'op-rb',
      machine: 'eu-vps',
      provider: 'provider-alpha',
      component: 'all',
      kind: 'install',
      state: 'failed',
      phase: 'verifying',
      stepIndex: 1,
      stepCount: 2,
      stepText: 'Blocked',
      percent: null,
      cancellable: false,
      errorCode: 'region_blocked',
      recoveryAction: 'enable_proxy',
      updatedMs: 1
    }
  });

  const localGuidance = regionBlockedGuidance({ name: 'Alpha AI', supportsProxy: true }, localHost);
  assert.equal(localGuidance.canConfigureProxy, false);
  assert.equal(localGuidance.ctaLabel, 'Re-check');
  assert.match(localGuidance.message, /US VPN or Tailscale exit node/);

  const remoteProxyGuidance = regionBlockedGuidance(
    { name: 'Alpha AI', supportsProxy: true },
    remoteHost
  );
  assert.equal(remoteProxyGuidance.canConfigureProxy, true);
  assert.equal(remoteProxyGuidance.ctaLabel, 'Enable US Proxy');

  const remoteNoProxyGuidance = regionBlockedGuidance(
    { name: 'Beta AI', supportsProxy: false },
    remoteHost
  );
  assert.equal(remoteNoProxyGuidance.canConfigureProxy, false);
  assert.equal(remoteNoProxyGuidance.ctaLabel, 'Re-check');

  // Local failed host with enable_proxy must NEVER surface US Proxy button; remote + supportsProxy does.
  const localFailedOnly = makeEntry({
    supportsProxy: true,
    hosts: [{ ...localHost, op: remoteHost.op }]
  });
  assert.equal(findProxyEligibleFailedHost(localFailedOnly), null);

  const remoteFailedEntry = makeEntry({
    supportsProxy: true,
    hosts: [localHost, remoteHost]
  });
  assert.equal(findProxyEligibleFailedHost(remoteFailedEntry)?.machineName, 'eu-vps');
});

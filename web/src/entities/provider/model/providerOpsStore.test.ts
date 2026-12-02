import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  applyCatalogToSnapshot,
  applyDetectionsToSnapshot,
  applyOpEventToSnapshot,
  applyProvisionPolicyToSnapshot,
  createInitialProviderOpsSnapshot,
  hostOpKey,
  removeOpForHostFromSnapshot,
  reservedProviderIdsFromRecipes,
  runSettledOpSideEffects,
  upsertOpsToSnapshot
} from './providerOpsModel.ts';
import type { ProviderCatalogDto, ProviderCatalogRecipeDto, ProviderProvisionOpDto } from '@/shared/api';

function recipe(id: string, name: string, sortOrder: number): ProviderCatalogRecipeDto {
  return {
    id,
    name,
    sortOrder,
    adapterKind: 'node_bundle_acp',
    hasExternalAdapter: true,
    cliBinaryName: id,
    estimatedDownloadMb: 18
  };
}

function makeOp(overrides: Partial<ProviderProvisionOpDto>): ProviderProvisionOpDto {
  return {
    opId: 'op-1',
    machine: 'local',
    provider: 'claude',
    component: 'all',
    kind: 'install',
    state: 'running',
    phase: 'downloading',
    stepIndex: 1,
    stepCount: 4,
    stepText: 'Downloading…',
    percent: 40,
    cancellable: true,
    updatedMs: 100,
    ...overrides
  };
}

test('applyCatalogToSnapshot loads ordered recipes, OS-aware label, policies, and host detections', () => {
  const snap0 = createInitialProviderOpsSnapshot();
  const snap1 = applyCatalogToSnapshot(snap0, {
    localMachineLabel: 'This computer',
    recipes: [recipe('codex', 'Codex', 2), recipe('claude', 'Claude Code', 1)],
    policies: [
      { provider: 'claude', provisioned: true, enabled: true, autoSyncRemotes: true, pausedMachines: ['eu-box'] }
    ],
    detections: [
      {
        provider: 'claude',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '2.1.0',
        adapterStatus: 'installed'
      }
    ],
    detectionsByMachine: {
      'Workbox test': [
        {
          provider: 'codex',
          machine: 'Workbox test',
          cliStatus: 'missing',
          adapterStatus: 'missing'
        }
      ]
    }
  });

  assert.equal(snap1.catalogLoaded, true);
  assert.equal(snap1.localMachineLabel, 'This computer');
  assert.deepEqual(
    snap1.recipes.map((r) => r.id),
    ['claude', 'codex']
  );
  assert.equal(snap1.policiesByProvider.claude?.provisioned, true);
  assert.equal(snap1.detectionsByKey[hostOpKey('local', 'claude')]?.cliVersion, '2.1.0');
  assert.equal(snap1.detectionsByKey[hostOpKey('Workbox test', 'codex')]?.cliStatus, 'missing');
  assert.deepEqual([...reservedProviderIdsFromRecipes(snap1.recipes)], ['claude', 'codex']);
});

test('applyOpEventToSnapshot keeps parallel machine ops isolated and emits completed ops once', () => {
  const snap0 = createInitialProviderOpsSnapshot();
  const localOp = makeOp({ opId: 'op-local', machine: 'local', state: 'running', percent: 35, updatedMs: 100 });
  const remoteOp = makeOp({ opId: 'op-wb', machine: 'Workbox test', state: 'running', percent: 70, updatedMs: 101 });

  const step1 = applyOpEventToSnapshot(snap0, {
    type: 'state',
    seq: 1,
    items: [
      { key: localOp.opId, item: localOp },
      { key: remoteOp.opId, item: remoteOp }
    ]
  });
  assert.equal(step1.completedOps.length, 0);
  assert.equal(step1.snapshot.opsByKey[hostOpKey('local', 'claude')]?.opId, 'op-local');
  assert.equal(step1.snapshot.opsByKey[hostOpKey('Workbox test', 'claude')]?.opId, 'op-wb');

  const doneRemote = { ...remoteOp, state: 'completed', percent: 100, updatedMs: 200 };
  const step2 = applyOpEventToSnapshot(step1.snapshot, {
    type: 'change',
    key: remoteOp.opId,
    item: doneRemote
  });
  assert.equal(step2.completedOps.length, 1);
  assert.equal(step2.completedOps[0].opId, 'op-wb');
  assert.equal(step2.snapshot.opsByKey[hostOpKey('local', 'claude')]?.state, 'running');

  const step3 = applyOpEventToSnapshot(step2.snapshot, {
    type: 'change',
    key: remoteOp.opId,
    item: { ...doneRemote, updatedMs: 201 }
  });
  assert.equal(step3.completedOps.length, 0);

  const failedRemote = { ...remoteOp, state: 'failed', errorDetail: 'Network error', updatedMs: 205 };
  const step4 = applyOpEventToSnapshot(step3.snapshot, {
    type: 'change',
    key: remoteOp.opId,
    item: failedRemote
  });
  const dismissed = removeOpForHostFromSnapshot(step4.snapshot, 'Workbox test', 'claude');
  assert.equal(dismissed.opsByKey[hostOpKey('Workbox test', 'claude')], undefined);
  assert.equal(dismissed.opsByKey[hostOpKey('local', 'claude')]?.opId, 'op-local');
});

test('applyProvisionPolicyToSnapshot and applyDetectionsToSnapshot update policy & detection snapshots', () => {
  const snap0 = createInitialProviderOpsSnapshot();
  const snap1 = applyProvisionPolicyToSnapshot(snap0, 'codex', true);
  assert.equal(snap1.policiesByProvider.codex?.provisioned, true);

  const snap2 = applyDetectionsToSnapshot(snap1, 'local', [
    {
      machine: 'local',
      provider: 'codex',
      cliStatus: 'outdated',
      cliVersion: '0.99.0',
      latestVersion: '1.0.0',
      adapterStatus: 'installed'
    }
  ]);
  assert.equal(snap2.detectionsByKey[hostOpKey('local', 'codex')]?.cliStatus, 'outdated');
  assert.equal(snap2.detectionsByKey[hostOpKey('local', 'codex')]?.machine, 'local');
});

test('running to failed/blocked triggers catalog reload, clears auto-sign-in, reverts optimistic provisioned policy, and keeps Retry/Dismiss op', async () => {
  const initialCatalog: ProviderCatalogDto = {
    localMachineLabel: 'This computer',
    recipes: [recipe('claude', 'Claude Code', 1)],
    policies: [{ provider: 'claude', provisioned: false, enabled: false, autoSyncRemotes: true }],
    detections: [
      {
        provider: 'claude',
        machine: 'local',
        cliStatus: 'installed',
        cliVersion: '2.1.0',
        adapterStatus: 'missing'
      }
    ]
  };
  let snap = applyCatalogToSnapshot(createInitialProviderOpsSnapshot(), initialCatalog);
  // Optimistic policy + active running op started by Use Claude Code.
  snap = applyProvisionPolicyToSnapshot(snap, 'claude', true);
  const runningOp = makeOp({ opId: 'op-fail', machine: 'local', provider: 'claude', state: 'running', updatedMs: 100 });
  snap = upsertOpsToSnapshot(snap, [runningOp]);
  assert.equal(snap.policiesByProvider.claude?.provisioned, true);

  let pendingAutoSignInProvider: string | null = 'claude';
  const reloadedCatalog: ProviderCatalogDto = {
    ...initialCatalog,
    policies: [{ provider: 'claude', provisioned: false, enabled: false, autoSyncRemotes: true }]
  };
  let catalogReloads = 0;
  let agentRefreshes = 0;
  let detectCalls = 0;
  let notifyCount = 0;

  const failedOp: ProviderProvisionOpDto = {
    ...runningOp,
    state: 'failed',
    cancellable: false,
    errorCode: 'download_failed',
    errorDetail: 'Network timeout while fetching adapter',
    stepText: 'Network timeout while fetching adapter',
    updatedMs: 200
  };
  const failedEvt = applyOpEventToSnapshot(snap, {
    type: 'change',
    key: failedOp.opId,
    item: failedOp
  });
  snap = failedEvt.snapshot;
  assert.equal(failedEvt.completedOps.length, 0);
  assert.deepEqual(
    failedEvt.settledFailedOrCancelledOps.map((o) => o.opId),
    ['op-fail']
  );

  // Duplicate failed delivery must not re-trigger settlement side effects.
  const duplicateFailedEvt = applyOpEventToSnapshot(snap, {
    type: 'change',
    key: failedOp.opId,
    item: { ...failedOp, updatedMs: 201 }
  });
  assert.equal(duplicateFailedEvt.settledFailedOrCancelledOps.length, 0);

  // Stale RPC reply from start must not downgrade settled failed op back to active.
  snap = upsertOpsToSnapshot(snap, [{ ...runningOp, state: 'queued', updatedMs: 90 }]);
  assert.equal(snap.opsByKey[hostOpKey('local', 'claude')]?.state, 'failed');

  await runSettledOpSideEffects(failedEvt.completedOps, failedEvt.settledFailedOrCancelledOps, {
    reloadCatalog: async () => {
      catalogReloads += 1;
      snap = applyCatalogToSnapshot(snap, reloadedCatalog);
      return reloadedCatalog;
    },
    refreshAgents: async () => {
      agentRefreshes += 1;
    },
    detectNow: async () => {
      detectCalls += 1;
    },
    clearPendingAutoSignIn: (provider) => {
      if (pendingAutoSignInProvider === provider) pendingAutoSignInProvider = null;
    },
    notifyProvidersChanged: () => {
      notifyCount += 1;
    }
  });

  assert.equal(catalogReloads, 1);
  assert.equal(agentRefreshes, 1);
  assert.equal(detectCalls, 0);
  assert.equal(notifyCount, 1);
  assert.equal(pendingAutoSignInProvider, null);
  assert.equal(snap.policiesByProvider.claude?.provisioned, false);
  // Failed op stays in snapshot for Retry/Dismiss until explicitly dismissed.
  assert.equal(snap.opsByKey[hostOpKey('local', 'claude')]?.opId, 'op-fail');
  assert.equal(snap.opsByKey[hostOpKey('local', 'claude')]?.state, 'failed');

  const dismissed = removeOpForHostFromSnapshot(snap, 'local', 'claude');
  assert.equal(dismissed.opsByKey[hostOpKey('local', 'claude')], undefined);
});

test('running to cancelled triggers catalog reload, clears auto-sign-in, and reverts optimistic provisioned policy', async () => {
  const initialCatalog: ProviderCatalogDto = {
    localMachineLabel: 'This computer',
    recipes: [recipe('codex', 'Codex', 2)],
    policies: [{ provider: 'codex', provisioned: false, enabled: false, autoSyncRemotes: true }],
    detections: []
  };
  let snap = applyCatalogToSnapshot(createInitialProviderOpsSnapshot(), initialCatalog);
  snap = applyProvisionPolicyToSnapshot(snap, 'codex', true);
  const runningOp = makeOp({ opId: 'op-cancel', machine: 'local', provider: 'codex', state: 'running', updatedMs: 100 });
  snap = upsertOpsToSnapshot(snap, [runningOp]);
  assert.equal(snap.policiesByProvider.codex?.provisioned, true);

  let pendingAutoSignInProvider: string | null = 'codex';
  const cancelledOp: ProviderProvisionOpDto = {
    ...runningOp,
    state: 'cancelled',
    cancellable: false,
    errorCode: 'cancelled',
    stepText: 'Cancelled',
    updatedMs: 150
  };
  const cancelEvt = applyOpEventToSnapshot(snap, {
    type: 'change',
    key: cancelledOp.opId,
    item: cancelledOp
  });
  snap = cancelEvt.snapshot;
  assert.equal(cancelEvt.completedOps.length, 0);
  assert.deepEqual(
    cancelEvt.settledFailedOrCancelledOps.map((o) => o.opId),
    ['op-cancel']
  );

  // Repeating cancelled state must not emit again.
  const dupCancelEvt = applyOpEventToSnapshot(snap, {
    type: 'change',
    key: cancelledOp.opId,
    item: { ...cancelledOp, updatedMs: 151 }
  });
  assert.equal(dupCancelEvt.settledFailedOrCancelledOps.length, 0);

  let catalogReloads = 0;
  await runSettledOpSideEffects(cancelEvt.completedOps, cancelEvt.settledFailedOrCancelledOps, {
    reloadCatalog: async () => {
      catalogReloads += 1;
      snap = applyCatalogToSnapshot(snap, initialCatalog);
      return initialCatalog;
    },
    refreshAgents: async () => {},
    detectNow: async () => {},
    clearPendingAutoSignIn: (provider) => {
      if (pendingAutoSignInProvider === provider) pendingAutoSignInProvider = null;
    },
    notifyProvidersChanged: () => {}
  });

  assert.equal(catalogReloads, 1);
  assert.equal(pendingAutoSignInProvider, null);
  assert.equal(snap.policiesByProvider.codex?.provisioned, false);
});

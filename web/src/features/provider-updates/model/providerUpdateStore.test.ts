import assert from 'node:assert/strict';
import test from 'node:test';
import {
  buildProviderUpdateStatus,
  createInitialProviderUpdateState,
  createProviderUpdateOperations,
  restartReconnectStep,
  runProviderUpdateCheck,
  runProviderUpdateInstall,
  type ProviderUpdateOperations,
  type ProviderUpdateStatus
} from './providerUpdateCoordinator.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

test('aborted check on unmount never publishes a late network reply into state', async () => {
  const state = createInitialProviderUpdateState();
  const gate = deferred<ProviderUpdateStatus>();
  const owner = new AbortController();

  const ops: ProviderUpdateOperations = {
    check: () => gate.promise,
    install: async () => {
      throw new Error('unused');
    },
    restart: async () => {}
  };

  const pending = runProviderUpdateCheck(state, owner.signal, ops);
  assert.equal(state.phase, 'checking');

  owner.abort();
  gate.resolve(
    buildProviderUpdateStatus(
      {
        updates: [
          { kind: 'adapter', name: 'custom-acp', current: '1.0.0', wanted: '1.1.0', state: 'behind' }
        ]
      },
      null
    )
  );
  await pending;

  assert.equal(state.phase, 'idle');
  assert.equal(state.status, null);
  assert.equal(state.message, '');
});

test('overlapping check calls are ignored while a check or install is already in flight', async () => {
  const state = createInitialProviderUpdateState();
  const checkGate = deferred<ProviderUpdateStatus>();
  let checkCalls = 0;
  let installCalls = 0;

  const ops: ProviderUpdateOperations = {
    check: () => {
      checkCalls += 1;
      return checkGate.promise;
    },
    install: async () => {
      installCalls += 1;
      return buildProviderUpdateStatus({ restartReady: '2.0.0', updates: [] }, null);
    },
    restart: async () => {}
  };

  const owner = new AbortController();
  const firstCheck = runProviderUpdateCheck(state, owner.signal, ops);
  const secondCheck = runProviderUpdateCheck(state, owner.signal, ops);

  assert.equal(checkCalls, 1, 'second overlapping check must be ignored');

  checkGate.resolve(
    buildProviderUpdateStatus(
      {
        updates: [
          { kind: 'adapter', name: 'generic-acp', current: '0.1.0', wanted: '0.2.0', state: 'behind' }
        ]
      },
      null
    )
  );
  await Promise.all([firstCheck, secondCheck]);
  assert.equal(state.phase, 'available');

  await runProviderUpdateInstall('generic-acp', state, owner.signal, ops);
  assert.equal(installCalls, 1);
  assert.equal(state.phase, 'restart');
  assert.equal(state.installingProvider, null);
});

test('remote restart reconnect state machine waits for disconnect before recheck', () => {
  let step = restartReconnectStep('waiting-for-drop', true);
  assert.equal(step, 'waiting-for-drop');
  step = restartReconnectStep(step, false);
  assert.equal(step, 'waiting-for-connect');
  step = restartReconnectStep(step, false);
  assert.equal(step, 'waiting-for-connect');
  step = restartReconnectStep(step, true);
  assert.equal(step, 'recheck');
});

test('remote adapter install calls installMachineUpdate while local install calls startMachineUpdates', async () => {
  const calls: string[] = [];
  const ops = createProviderUpdateOperations({
    findMachine: () => ({
      updates: [{ kind: 'adapter', name: 'generic-acp', current: '1.0.0', wanted: '1.1.0', state: 'behind' }]
    }),
    resolveLabel: (id) => id,
    fetchInstalledTools: async () => {
      calls.push('installed');
      return { adapters: { 'generic-acp': '1.0.0' } };
    },
    checkMachineUpdates: async (machine) => {
      calls.push(`check:${machine}`);
    },
    startMachineUpdates: async () => {
      calls.push('start:local');
    },
    installMachineUpdate: async (machine) => {
      calls.push(`install:${machine}`);
    },
    restartUpdatedProviders: async () => {}
  });

  const owner = new AbortController();
  const remoteState = createInitialProviderUpdateState();
  await runProviderUpdateCheck(remoteState, owner.signal, ops, 'workbox-test');
  await runProviderUpdateInstall('generic-acp', remoteState, owner.signal, ops, 'workbox-test');

  const localState = createInitialProviderUpdateState();
  await runProviderUpdateCheck(localState, owner.signal, ops);
  await runProviderUpdateInstall('generic-acp', localState, owner.signal, ops);

  assert.deepEqual(calls, [
    'check:workbox-test',
    'install:workbox-test',
    'installed',
    'start:local',
    'installed'
  ]);
});

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  cleanupCancelledAddMachine,
  executeSaveAndConnectMachine,
  resolveAddMachineCancelCleanup
} from './addMachineCancelCleanup.ts';
import { createInitialAddMachineDraft, filterSshHostSuggestions } from './remoteMachineEdits.ts';

test('resolveAddMachineCancelCleanup cancels SSH install and deletes unverified new machine rows on Cancel', () => {
  // New machine cancelled mid-save/connect before host_not_installed completes.
  assert.deepEqual(
    resolveAddMachineCancelCleanup({
      editingName: null,
      installingNow: false,
      savedMachineName: null,
      inFlightNewMachineName: 'gpu-box'
    }),
    { cancelInstallMachine: null, removeUnverifiedMachine: 'gpu-box' }
  );

  // New machine cancelled mid-SSH-install after host_not_installed -> cancels update AND deletes ghost row.
  assert.deepEqual(
    resolveAddMachineCancelCleanup({
      editingName: null,
      installingNow: true,
      savedMachineName: 'gpu-box',
      inFlightNewMachineName: null
    }),
    { cancelInstallMachine: 'gpu-box', removeUnverifiedMachine: 'gpu-box' }
  );

  // Existing machine cancelled mid-SSH-install -> cancels update WITHOUT deleting existing saved machine.
  assert.deepEqual(
    resolveAddMachineCancelCleanup({
      editingName: 'workbox',
      installingNow: true,
      savedMachineName: null,
      inFlightNewMachineName: null
    }),
    { cancelInstallMachine: 'workbox', removeUnverifiedMachine: null }
  );
});

test('cleanupCancelledAddMachine invokes cancelMachineUpdates then removeMachine and tolerates errors', async () => {
  const calls: string[] = [];
  await cleanupCancelledAddMachine(
    { cancelInstallMachine: 'gpu-box', removeUnverifiedMachine: 'gpu-box' },
    {
      cancelMachineUpdates: async ({ machine }) => {
        calls.push(`cancel:${machine}`);
        throw new Error('already finished');
      },
      removeMachine: async (name) => {
        calls.push(`remove:${name}`);
      }
    }
  );
  assert.deepEqual(calls, ['cancel:gpu-box', 'remove:gpu-box']);
});

test('executeSaveAndConnectMachine handles host_not_installed, rolls back unreachable new host, and aborts cleanly', async () => {
  const removed: string[] = [];
  const hostMissing = await executeSaveAndConnectMachine(
    {
      args: { name: 'new-remote', ssh: 'user@remote' },
      connectAfter: true,
      wasNew: true,
      existingSavedMachineName: null
    },
    {
      saveMachine: async () => undefined,
      connectMachine: async () => ({
        name: 'new-remote',
        connected: false,
        reasonCode: 'host_not_installed',
        reason: 'Host binary missing'
      }),
      removeMachine: async (name) => {
        removed.push(name);
      },
      isMachineConnected: (r) => Boolean(r.connected),
      presentErrorSummary: (e) => String(e),
      isAbort: () => false
    }
  );
  assert.deepEqual(hostMissing, {
    status: 'host_not_installed',
    machineName: 'new-remote',
    ssh: 'user@remote',
    detail: 'Host binary missing'
  });
  assert.equal(removed.length, 0);

  // Unreachable new machine is automatically rolled back on failure.
  const unreachable = await executeSaveAndConnectMachine(
    {
      args: { name: 'bad-remote', ssh: 'bad@host' },
      connectAfter: true,
      wasNew: true,
      existingSavedMachineName: null
    },
    {
      saveMachine: async () => undefined,
      connectMachine: async () => ({
        name: 'bad-remote',
        connected: false,
        reasonCode: 'ssh_unreachable',
        reason: 'Connection timed out'
      }),
      removeMachine: async (name) => {
        removed.push(name);
      },
      isMachineConnected: (r) => Boolean(r.connected),
      presentErrorSummary: (e) => String(e),
      isAbort: () => false
    }
  );
  assert.equal(unreachable.status, 'failed');
  if (unreachable.status === 'failed') {
    assert.equal(unreachable.savedMachineName, null);
    assert.match(unreachable.errorMessage, /Nothing was saved/);
  }
  assert.deepEqual(removed, ['bad-remote']);

  // Aborted request skips rollback error banners.
  const controller = new AbortController();
  const aborted = await executeSaveAndConnectMachine(
    {
      args: { name: 'cancel-box', ssh: 'cancel@host' },
      connectAfter: true,
      wasNew: true,
      existingSavedMachineName: null,
      signal: controller.signal
    },
    {
      saveMachine: async () => {
        controller.abort();
      },
      connectMachine: async () => ({ name: 'cancel-box', connected: false }),
      removeMachine: async () => undefined,
      isMachineConnected: (r) => Boolean(r.connected),
      presentErrorSummary: (e) => String(e),
      isAbort: () => false
    }
  );
  assert.deepEqual(aborted, { status: 'aborted' });
});

test('filterSshHostSuggestions & createInitialAddMachineDraft handle SSH filter and existing tokenFile', () => {
  const hosts = [
    { host: 'workbox', hostName: '10.0.0.2', user: 'dev', port: 22 },
    { host: 'gpu', hostName: 'gpu-node.internal', user: 'dev', port: 22 }
  ];
  assert.deepEqual(
    filterSshHostSuggestions(hosts, 'internal').map((h) => h.host),
    ['gpu']
  );
  assert.deepEqual(createInitialAddMachineDraft('workbox', {
    name: 'workbox',
    ssh: 'workbox',
    port: 9800,
    tokenFile: '~/.config/custom/env'
  }), {
    name: 'workbox',
    ssh: 'workbox',
    port: '9800',
    tokenFile: '~/.config/custom/env'
  });
});

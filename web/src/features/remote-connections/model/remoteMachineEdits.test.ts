import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  buildSaveMachineArgs,
  canInstallRemoteBackend,
  isHostNotInstalled,
  presentMachineStatus,
  shouldClearMachineStatusNotice
} from './remoteMachineEdits.ts';

test('buildSaveMachineArgs rejects duplicate (ssh, port) across distinct machine names while allowing edits and different ports', () => {
  const existing = [
    { name: 'workbox', ssh: 'Workbox-Test', port: 9797 },
    { name: 'gpu-box', ssh: 'user@gpu.local', port: 9807 }
  ];

  // Duplicate normalized (ssh, default port 9797) under a new name must fail.
  const dupDefault = buildSaveMachineArgs(
    { name: 'workbox-2', ssh: '  workbox-test  ', port: '', tokenFile: '' },
    existing,
    null
  );
  assert.equal(dupDefault.ok, false);
  if (!dupDefault.ok) {
    assert.match(dupDefault.error, /already saved as 'workbox'/);
  }

  // Duplicate explicit port must fail.
  const dupExplicit = buildSaveMachineArgs(
    { name: 'gpu-dup', ssh: 'USER@GPU.LOCAL', port: '9807', tokenFile: '' },
    existing,
    null
  );
  assert.equal(dupExplicit.ok, false);

  // Same SSH on a different port is allowed.
  const diffPort = buildSaveMachineArgs(
    { name: 'workbox-alt', ssh: 'workbox-test', port: '9817', tokenFile: '' },
    existing,
    null
  );
  assert.equal(diffPort.ok, true);

  // Editing the existing machine itself is allowed.
  const editSelf = buildSaveMachineArgs(
    { name: 'workbox', ssh: 'workbox-test', port: '9797', tokenFile: '' },
    existing,
    'workbox'
  );
  assert.equal(editSelf.ok, true);
});

test('presentMachineStatus distinguishes host_not_installed from ssh_unreachable offline failures', () => {
  const notInstalled = {
    name: 'workbox-test',
    kind: 'remote',
    reachable: false,
    checked: true,
    ssh: 'workbox-test',
    reason: "SSH connected to workbox-test, but Assembly host isn't installed there yet.",
    reasonCode: 'host_not_installed'
  };
  assert.equal(isHostNotInstalled(notInstalled), true);
  assert.equal(canInstallRemoteBackend(notInstalled), true);
  const notInstalledView = presentMachineStatus(notInstalled);
  assert.equal(notInstalledView.tone, 'attention');
  assert.equal(notInstalledView.chipLabel, 'Not installed');

  const offline = {
    name: 'dead-box',
    kind: 'remote',
    reachable: false,
    checked: true,
    ssh: 'dead-box',
    reason: "couldn't reach dead-box over ssh (ssh exit 255)",
    reasonCode: 'ssh_unreachable'
  };
  assert.equal(isHostNotInstalled(offline), false);
  const offlineView = presentMachineStatus(offline);
  assert.equal(offlineView.tone, 'bad');
  assert.equal(offlineView.chipLabel, 'Offline');
});

test('shouldClearMachineStatusNotice clears stale install_started notices on failure or completion while keeping unrelated info notices', () => {
  const startedNotice = {
    about: 'workbox-test',
    text: 'Started installing Assembly on workbox-test.',
    kind: 'install_started' as const
  };

  // Transition from updating=true to updating=false with failure note clears stale notice.
  assert.equal(
    shouldClearMachineStatusNotice(
      startedNotice,
      {
        name: 'workbox-test',
        updating: false,
        updateNote: 'Install failed: folder unrecognized',
        updateErrorReason: 'install_unrecognized'
      },
      { updating: true, updateNote: 'Checking remote…' }
    ),
    true
  );

  // Fast failure that arrived before statusNotice was rendered still clears immediately.
  assert.equal(
    shouldClearMachineStatusNotice(
      startedNotice,
      {
        name: 'workbox-test',
        updating: false,
        updateNote: 'Install failed: folder unrecognized',
        updateErrorReason: 'install_unrecognized'
      },
      undefined
    ),
    true
  );

  // Backend progress note appearing supersedes the transient "Started installing" text.
  assert.equal(
    shouldClearMachineStatusNotice(
      startedNotice,
      { name: 'workbox-test', updating: true, updateNote: 'Downloading release…' },
      { updating: true, updateNote: null }
    ),
    true
  );

  // Unrelated info notice stays visible when machine update state is unchanged.
  assert.equal(
    shouldClearMachineStatusNotice(
      { about: 'workbox-test', text: 'Connected to workbox-test.', kind: 'info' },
      { name: 'workbox-test', reachable: true, updating: false, updateNote: null },
      { updating: false, updateNote: null }
    ),
    false
  );
});

import assert from 'node:assert/strict';
import test from 'node:test';
import {
  connectedRemoteMachineNames,
  type MachineSummary
} from '../../../entities/machine/model/machineSummary.ts';
import {
  closeProjectSetupRequest,
  consumeProjectSetupAutoSelectMachine,
  createInitialProjectSetupRequestState,
  isProjectSetupVisible,
  openProjectSetupRequest,
  suspendProjectSetupForAddRemote,
  suspendProjectSetupForManageRemotes,
  syncProjectSetupAddRemoteModal,
  syncProjectSetupFullFrameScreen,
  type ProjectSetupRequest
} from '../../../entities/project/model/projectSetupRequestState.ts';

function makeSetupRequest(
  overrides: Partial<Extract<ProjectSetupRequest, { mode: 'setup' }>> = {}
): Extract<ProjectSetupRequest, { mode: 'setup' }> {
  return {
    mode: 'setup',
    source: 'rail',
    initialTab: 'clone',
    machine: 'local',
    onCreated: () => {},
    ...overrides
  };
}

function makeMachine(
  name: string,
  options: { local?: boolean; connected?: boolean; reachable?: boolean; status?: string } = {}
): MachineSummary {
  return {
    name,
    local: options.local ?? false,
    kind: options.local ? 'local' : 'remote',
    connected: options.connected ?? false,
    reachable: options.reachable ?? false,
    status: options.status
  };
}

test('add-remote suspend/resume preserves request identity and auto-selects a newly connected remote', () => {
  const onCreated = () => {};
  const request = makeSetupRequest({ onCreated });
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), request);
  const initialRequestId = state.requestId;

  state = suspendProjectSetupForAddRemote(state, ['existing-box']);
  assert.equal(isProjectSetupVisible(state), false);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(state.suspended?.reason, 'add-remote');

  // AddMachineModal opens, then closes after "Add & connect" brings workbox-test online.
  state = syncProjectSetupAddRemoteModal(state, true, ['existing-box']);
  assert.equal(isProjectSetupVisible(state), false);

  state = syncProjectSetupAddRemoteModal(state, false, ['existing-box', 'workbox-test']);
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(
    state.current?.mode === 'setup' ? state.current.onCreated : undefined,
    onCreated
  );

  const firstConsume = consumeProjectSetupAutoSelectMachine(state);
  assert.equal(firstConsume.machine, 'workbox-test');
  const secondConsume = consumeProjectSetupAutoSelectMachine(firstConsume.state);
  assert.equal(secondConsume.machine, null);
});

test('add-remote P1 guard ignores disconnected/Save-only remotes and Cancel without switching machine', () => {
  const initialMachines: MachineSummary[] = [
    makeMachine('local', { local: true, connected: true, reachable: true }),
    makeMachine('existing-box', { connected: true, reachable: true })
  ];
  const request = makeSetupRequest({ initialTab: 'existing' });
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), request);
  const initialRequestId = state.requestId;

  state = suspendProjectSetupForAddRemote(state, connectedRemoteMachineNames(initialMachines));
  state = syncProjectSetupAddRemoteModal(state, true, connectedRemoteMachineNames(initialMachines));

  // User saves a new remote with "Save only" (not connected) and closes AddMachineModal.
  const afterSaveOnly: MachineSummary[] = [
    ...initialMachines,
    makeMachine('saved-offline', { connected: false, reachable: false, status: 'disconnected' })
  ];
  assert.deepEqual(connectedRemoteMachineNames(afterSaveOnly), ['existing-box']);

  state = syncProjectSetupAddRemoteModal(state, false, connectedRemoteMachineNames(afterSaveOnly));
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(state.pendingAutoSelectMachine, null);

  // Cancelling a second add-remote round trip also preserves request identity without switching.
  state = suspendProjectSetupForAddRemote(state, connectedRemoteMachineNames(afterSaveOnly));
  state = syncProjectSetupAddRemoteModal(state, true, connectedRemoteMachineNames(afterSaveOnly));
  state = syncProjectSetupAddRemoteModal(state, false, connectedRemoteMachineNames(afterSaveOnly));
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(state.pendingAutoSelectMachine, null);
});

test('manage-remotes suspends while Settings is open, ignores nested AddMachineModal, and resumes on Settings close', () => {
  const request = makeSetupRequest({ initialTab: 'new' });
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), request);
  const initialRequestId = state.requestId;

  state = suspendProjectSetupForManageRemotes(state);
  assert.equal(isProjectSetupVisible(state), false);
  assert.equal(state.suspended?.reason, 'manage-remotes');

  state = syncProjectSetupFullFrameScreen(state, 'settings');
  assert.equal(isProjectSetupVisible(state), false);

  // Opening and closing AddMachineModal inside Settings → Connections must not prematurely resume setup.
  state = syncProjectSetupAddRemoteModal(state, true, []);
  state = syncProjectSetupAddRemoteModal(state, false, ['workbox-test']);
  assert.equal(isProjectSetupVisible(state), false);
  assert.equal(state.suspended?.reason, 'manage-remotes');

  // Closing Settings returns fullFrameScreen to null and resumes ProjectSetupDialog intact.
  state = syncProjectSetupFullFrameScreen(state, null);
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(state.pendingAutoSelectMachine, null);
});

test('P1 guard #2 clears suspended setup when navigating from Settings to another full-frame screen', () => {
  for (const destination of ['projects', 'workflows', 'build-board', 'agent-mail', 'pull-requests']) {
    let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), makeSetupRequest());
    state = suspendProjectSetupForManageRemotes(state);
    state = syncProjectSetupFullFrameScreen(state, 'settings');
    state = syncProjectSetupFullFrameScreen(state, destination);

    assert.equal(state.current, null, `navigating to ${destination} must clear current request`);
    assert.equal(state.suspended, null, `navigating to ${destination} must clear suspended state`);
    assert.equal(isProjectSetupVisible(state), false);

    // Later closing that screen back to null must never pop back a zombie dialog.
    state = syncProjectSetupFullFrameScreen(state, null);
    assert.equal(state.current, null);
    assert.equal(isProjectSetupVisible(state), false);
  }
});

test('P1 guard #2 clears suspended state and bumps requestId when starting a brand-new setup or folder picker while suspended', () => {
  const firstRequest = makeSetupRequest({ initialTab: 'existing' });
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), firstRequest);
  const firstRequestId = state.requestId;

  state = suspendProjectSetupForAddRemote(state, []);
  state = syncProjectSetupAddRemoteModal(state, true, []);
  assert.equal(isProjectSetupVisible(state), false);

  const secondRequest: ProjectSetupRequest = {
    mode: 'pickFolder',
    source: 'projects',
    machine: 'local',
    initialPath: '/tmp',
    onPicked: () => {}
  };
  state = openProjectSetupRequest(state, secondRequest);
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, secondRequest);
  assert.equal(state.suspended, null);
  assert.equal(state.pendingAutoSelectMachine, null);
  assert.equal(state.requestId, firstRequestId + 1);

  // Closing the old AddMachineModal later must be a no-op on the new request.
  state = syncProjectSetupAddRemoteModal(state, false, ['late-box']);
  assert.equal(state.current, secondRequest);
  assert.equal(state.pendingAutoSelectMachine, null);
});

test('explicit Cancel/Close clears current, suspended, and pending auto-select state while keeping requestId monotonic', () => {
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), makeSetupRequest());
  const firstId = state.requestId;

  state = suspendProjectSetupForAddRemote(state, []);
  state = syncProjectSetupAddRemoteModal(state, true, []);
  state = syncProjectSetupAddRemoteModal(state, false, ['workbox-test']);
  assert.equal(state.pendingAutoSelectMachine, 'workbox-test');

  state = closeProjectSetupRequest(state);
  assert.equal(state.current, null);
  assert.equal(state.suspended, null);
  assert.equal(state.pendingAutoSelectMachine, null);
  assert.equal(isProjectSetupVisible(state), false);

  state = openProjectSetupRequest(state, makeSetupRequest({ initialTab: 'new' }));
  assert.equal(state.requestId, firstId + 1);
  assert.equal(isProjectSetupVisible(state), true);
});

test('add-remote closing into Settings hands off to manage-remotes until Settings closes, while Projects resumes directly', () => {
  const request = makeSetupRequest({ source: 'projects', initialTab: 'new' });
  let state = openProjectSetupRequest(createInitialProjectSetupRequestState(), request);
  const initialRequestId = state.requestId;

  // AddMachineModal closes directly into Settings → Connections (e.g. "Install Assembly now").
  state = suspendProjectSetupForAddRemote(state, ['existing-box']);
  state = syncProjectSetupAddRemoteModal(state, true, ['existing-box'], 'projects');
  state = syncProjectSetupAddRemoteModal(state, false, ['existing-box'], 'settings');

  assert.equal(isProjectSetupVisible(state), false);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(state.suspended?.reason, 'manage-remotes');
  assert.equal(state.suspended?.sawTargetOpen, true);
  assert.equal(state.pendingAutoSelectMachine, null);

  // Closing Settings returns fullFrameScreen to null and resumes ProjectSetupDialog intact.
  state = syncProjectSetupFullFrameScreen(state, null);
  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);

  // Opening AddMachineModal from the Projects screen and closing normally still resumes immediately.
  state = suspendProjectSetupForAddRemote(state, ['existing-box']);
  state = syncProjectSetupAddRemoteModal(state, true, ['existing-box'], 'projects');
  state = syncProjectSetupAddRemoteModal(state, false, ['existing-box', 'workbox-test'], 'projects');

  assert.equal(isProjectSetupVisible(state), true);
  assert.equal(state.current, request);
  assert.equal(state.requestId, initialRequestId);
  assert.equal(consumeProjectSetupAutoSelectMachine(state).machine, 'workbox-test');
});

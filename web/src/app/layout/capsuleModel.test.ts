import assert from 'node:assert/strict';
import { test } from 'node:test';
import { deriveCapsuleState, summarizeTrack1Tools, summarizeTrack2Updates } from './capsuleModel.ts';

test('capsule signal priority orders downloading > update_ready > attention > onboarding > calm and explains updates plainly', () => {
  const downloading = deriveCapsuleState({
    machines: [{ name: 'local', local: true, updating: true, updatePercent: 42, restartReady: '0.2.0' }],
    signedInProviderCount: 0,
    needsSignInCount: 1,
    sessionCount: 0,
    secondaryTabCount: 0,
    githubConnected: false,
    remoteMachineCount: 0,
    onboardingDismissed: false
  });
  assert.equal(downloading.signal, 'downloading');
  assert.equal(downloading.update.updating, true);
  assert.equal(downloading.update.percent, 42);
  assert.equal(downloading.update.restartReady, '0.2.0');

  const ready = deriveCapsuleState({
    machines: [
      {
        name: 'Workbox test',
        local: false,
        kind: 'ssh',
        updates: [
          { kind: 'backend', name: 'backend', state: 'behind' },
          { kind: 'adapter', name: 'claude-agent-acp', state: 'behind' }
        ]
      },
      {
        name: 'Locked box',
        local: false,
        kind: 'ssh',
        cantUpdate: 'custom token file',
        updates: [{ kind: 'backend', name: 'backend', state: 'behind' }]
      }
    ],
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 1,
    secondaryTabCount: 1,
    githubConnected: true,
    remoteMachineCount: 1,
    onboardingDismissed: true
  });
  assert.equal(ready.signal, 'update_ready');
  assert.equal(ready.update.actionable, true);
  assert.equal(ready.update.behindCount, 2);
  assert.deepEqual(ready.update.behindRemoteNames, ['Workbox test']);

  const attention = deriveCapsuleState({
    machines: [{ name: 'local', local: true }],
    signedInProviderCount: 0,
    needsSignInCount: 2,
    sessionCount: 0,
    secondaryTabCount: 0,
    githubConnected: false,
    remoteMachineCount: 0,
    onboardingDismissed: false
  });
  assert.equal(attention.signal, 'attention');
  assert.equal(attention.showOnboarding, true);

  const onboarding = deriveCapsuleState({
    machines: [{ name: 'local', local: true }],
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 2,
    secondaryTabCount: 0,
    githubConnected: false,
    remoteMachineCount: 0,
    onboardingDismissed: false
  });
  assert.equal(onboarding.signal, 'onboarding');
  assert.equal(onboarding.completedSteps, 2);
  assert.equal(onboarding.totalSteps, 5);
  assert.equal(onboarding.showOnboarding, true);

  const calm = deriveCapsuleState({
    machines: [{ name: 'local', local: true }],
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 2,
    secondaryTabCount: 1,
    githubConnected: true,
    remoteMachineCount: 1,
    onboardingDismissed: false
  });
  assert.equal(calm.signal, 'calm');
  assert.equal(calm.latched, false);
  assert.equal(calm.showOnboarding, false);
});

test('Orb 2 latches on every non-calm signal and collapses only on calm', () => {
  const freshOnboarding = deriveCapsuleState({
    machines: [{ name: 'local', local: true }],
    signedInProviderCount: 0,
    needsSignInCount: 0,
    sessionCount: 0,
    secondaryTabCount: 0,
    githubConnected: false,
    remoteMachineCount: 0,
    onboardingDismissed: false,
    detectedCount: 2
  });
  assert.equal(freshOnboarding.signal, 'onboarding');
  assert.equal(freshOnboarding.latched, true);
  assert.equal(freshOnboarding.dotTone, 'amber');
  assert.equal(freshOnboarding.completedSteps, 0);

  const waitingIdle = deriveCapsuleState({
    machines: [
      {
        name: 'local',
        local: true,
        applyWaitingIdle: true,
        applyWaitingCount: 3,
        restartReady: '0.9.0'
      }
    ],
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 1,
    secondaryTabCount: 1,
    githubConnected: true,
    remoteMachineCount: 0,
    onboardingDismissed: true
  });
  assert.equal(waitingIdle.signal, 'waiting_idle');
  assert.equal(waitingIdle.latched, true);
  assert.equal(waitingIdle.dotTone, 'amber');
  assert.equal(waitingIdle.track2.waitingIdle, true);
  assert.equal(waitingIdle.track2.waitingCount, 3);
});

test('Track 1 running or deferred never hides Track 2 ready/buttons, and honors OS local label', () => {
  const machines = [
    {
      name: 'local',
      local: true,
      restartReady: '0.4.0',
      autoToolsStatus: {
        running: true,
        deferredCount: 1,
        currentLabel: 'Updating claude-agent-acp (This computer)'
      },
      updates: [
        { kind: 'desktop', name: 'desktop', current: '0.3.9', wanted: '0.4.0', state: 'behind', stageState: 'staged', stagedVersion: '0.4.0' },
        { kind: 'adapter', name: 'claude-agent-acp', current: '0.1.0', wanted: '0.2.0', state: 'behind', stageState: 'downloading' },
        { kind: 'cli', name: 'codex', current: '1.0.0', wanted: '1.1.0', state: 'behind', stageState: 'waiting_idle' }
      ]
    },
    {
      name: 'Workbox test',
      local: false,
      kind: 'ssh',
      updates: [{ kind: 'backend', name: 'backend', current: '0.3.9', wanted: '0.4.0', state: 'behind', stageState: 'staged', stagedVersion: '0.4.0' }]
    }
  ];

  const track2 = summarizeTrack2Updates(machines, 'This computer');
  const track1 = summarizeTrack1Tools(machines, 'This computer');
  const state = deriveCapsuleState({
    machines,
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 1,
    secondaryTabCount: 1,
    githubConnected: true,
    remoteMachineCount: 1,
    onboardingDismissed: true,
    localMachineLabel: 'This computer'
  });

  assert.equal(track1.active, true);
  assert.equal(track1.running, true);
  assert.equal(track1.waitingCount, 2);
  assert.equal(track2.ready, true);
  assert.equal(track2.primaryButtonLabel, 'Update & Restart');
  assert.deepEqual(track2.targetLabels, ['This computer (App)', 'Workbox test (Backend)']);
  assert.equal(state.signal, 'update_ready');
  assert.equal(state.dotTone, 'emerald');
});

test('active provider_ops progress drives downloading orb ring for numeric and step-only installers', () => {
  const stepOnly = deriveCapsuleState({
    machines: [{ name: 'local', local: true }],
    signedInProviderCount: 0,
    needsSignInCount: 0,
    sessionCount: 0,
    secondaryTabCount: 0,
    githubConnected: false,
    remoteMachineCount: 0,
    onboardingDismissed: false,
    activeProviderOps: [
      {
        opId: 'op-agy',
        machine: 'local',
        provider: 'antigravity',
        component: 'all',
        kind: 'install',
        state: 'running',
        phase: 'downloading',
        stepIndex: 2,
        stepCount: 4,
        stepText: 'Running Antigravity installer…',
        percent: null,
        cancellable: true,
        updatedMs: 100
      }
    ]
  });

  assert.equal(stepOnly.signal, 'downloading');
  assert.equal(stepOnly.latched, true);
  assert.equal(stepOnly.providerInstall.active, true);
  assert.equal(stepOnly.providerInstall.percent, null);
  assert.equal(stepOnly.orbRingFraction, 0.5);
});

test('Track-1-only behind items (adapters / Homebrew external CLIs) never trigger phantom update_ready Orb 2', () => {
  const track1Only = deriveCapsuleState({
    machines: [
      {
        name: 'local',
        local: true,
        updates: [
          { kind: 'desktop', name: 'desktop', current: '0.4.0', wanted: '0.4.0', state: 'current' },
          { kind: 'adapter', name: 'claude-agent-acp', current: '0.1.0', wanted: '0.2.0', state: 'behind' },
          {
            kind: 'cli',
            name: 'codex',
            current: '1.0.0',
            wanted: '1.1.0',
            state: 'behind',
            stageState: 'external_managed',
            managedBy: 'homebrew'
          }
        ]
      }
    ],
    signedInProviderCount: 1,
    needsSignInCount: 0,
    sessionCount: 2,
    secondaryTabCount: 1,
    githubConnected: true,
    remoteMachineCount: 1,
    onboardingDismissed: false
  });

  assert.equal(track1Only.track2.actionable, false);
  assert.equal(track1Only.update.actionable, true);
  assert.equal(track1Only.signal, 'calm');
  assert.equal(track1Only.latched, false);
  assert.equal(track1Only.dotTone, null);
});

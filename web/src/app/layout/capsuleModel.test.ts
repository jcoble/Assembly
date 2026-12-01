import assert from 'node:assert/strict';
import { test } from 'node:test';
import { deriveCapsuleState } from './capsuleModel.ts';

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
  assert.equal(calm.showOnboarding, false);
});

import assert from 'node:assert/strict';
import test from 'node:test';
import {
  runProviderCliCheck,
  unwrapConfigurationTargetId,
  type CliCheckCallArgs,
  type CliUpdateState
} from './providerCliUpdateCoordinator.ts';

test('updates/checkCli uses 64-char hex agent.targetId and accepts empty default accountContext', async () => {
  const validTargetId = 'a'.repeat(64);
  const calls: CliCheckCallArgs[] = [];
  const state: CliUpdateState = {
    checking: false,
    updating: null,
    statuses: [],
    message: ''
  };

  const owner = new AbortController();
  await runProviderCliCheck(state, owner.signal, {
    findMachine: () => ({ engine: 'engine-local', updates: [] }),
    localEngineMachine: () => 'engine-local',
    agentsForCatalog: () => [
      {
        id: 'claude',
        name: 'Claude Code',
        providerTargetId: 'claude/default',
        targetId: validTargetId,
        accountContext: ''
      },
      {
        id: 'invalid-target',
        name: 'Invalid Target',
        providerTargetId: 'invalid-target/default',
        targetId: 'not-a-64-char-hex-hash',
        accountContext: ''
      },
      {
        id: 'missing-context',
        name: 'Missing Context',
        providerTargetId: 'missing-context/default',
        targetId: 'b'.repeat(64),
        accountContext: null
      }
    ],
    resolveLabel: (id) => id,
    fetchInstalledTools: async () => ({ clis: [] }),
    checkProviderCli: async (args) => {
      calls.push(args);
      return {
        installedVersion: '2.1.0',
        candidate: { version: '2.2.0' },
        comparison: 'behind',
        reason: null
      };
    },
    formatError: (error) => String(error)
  });

  assert.deepEqual(calls, [
    {
      machineId: 'engine-local',
      providerId: 'claude',
      accountContext: '',
      configurationTargetId: validTargetId
    }
  ]);
  assert.deepEqual(state.statuses, [
    {
      provider: 'claude',
      label: 'Claude Code',
      version: '2.1.0',
      availableVersion: '2.2.0',
      comparison: 'behind',
      error: null
    }
  ]);
  assert.equal(state.checking, false);
  assert.equal(state.message, '');
});

test('remote targetId unwraps <64-hex-prefix>:<64-hex> and <machineId>:<64-hex> while rejecting mismatches', async () => {
  const remotePrefixHash = '7'.repeat(64);
  const rawTargetA = 'a'.repeat(64);
  const rawTargetB = 'b'.repeat(64);
  const machineId = 'engine-remote-1';

  assert.equal(
    unwrapConfigurationTargetId(`${remotePrefixHash}:${rawTargetA}`, { isRemote: true, machineId }),
    rawTargetA
  );
  assert.equal(
    unwrapConfigurationTargetId(`${machineId}:${rawTargetB}`, { isRemote: true, machineId }),
    rawTargetB
  );
  assert.equal(
    unwrapConfigurationTargetId(`other-machine:${rawTargetA}`, { isRemote: true, machineId }),
    null
  );
  assert.equal(
    unwrapConfigurationTargetId(`${remotePrefixHash}:${rawTargetA}`, { isRemote: false, machineId }),
    null
  );

  const calls: CliCheckCallArgs[] = [];
  const state: CliUpdateState = {
    checking: false,
    updating: null,
    statuses: [],
    message: ''
  };
  const owner = new AbortController();
  await runProviderCliCheck(
    state,
    owner.signal,
    {
      findMachine: () => ({ engine: machineId, updates: [] }),
      localEngineMachine: () => 'engine-local',
      agentsForCatalog: () => [
        {
          id: 'claude',
          name: 'Claude Code',
          providerTargetId: 'claude/',
          targetId: `${remotePrefixHash}:${rawTargetA}`,
          accountContext: ''
        },
        {
          id: 'codex',
          name: 'Codex',
          providerTargetId: 'codex/',
          targetId: `${machineId}:${rawTargetB}`,
          accountContext: ''
        },
        {
          id: 'mismatched',
          name: 'Mismatched',
          providerTargetId: 'mismatched/',
          targetId: `wrong-machine:${'c'.repeat(64)}`,
          accountContext: ''
        }
      ],
      resolveLabel: (id) => id,
      fetchInstalledTools: async () => ({ clis: [] }),
      checkProviderCli: async (args) => {
        calls.push(args);
        return {
          installedVersion: '2.1.0',
          candidate: { version: '2.2.0' },
          comparison: 'update_available',
          reason: null
        };
      },
      formatError: (error) => String(error)
    },
    'Workbox Test'
  );

  assert.deepEqual(calls, [
    {
      machineId,
      providerId: 'claude',
      accountContext: '',
      configurationTargetId: rawTargetA
    },
    {
      machineId,
      providerId: 'codex',
      accountContext: '',
      configurationTargetId: rawTargetB
    }
  ]);
  assert.equal(state.statuses.length, 2);
});

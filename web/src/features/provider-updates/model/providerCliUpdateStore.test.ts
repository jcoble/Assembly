import assert from 'node:assert/strict';
import test from 'node:test';
import {
  runProviderCliCheck,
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

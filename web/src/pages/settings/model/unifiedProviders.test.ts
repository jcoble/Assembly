import assert from 'node:assert/strict';
import { test } from 'node:test';
import { buildUnifiedProviders } from './unifiedProviders.ts';

test('disconnected or unmirrored remote never falls back to machine.name as engineMachine', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-engine-1',
    machines: [
      { name: 'local', local: true, kind: 'local', connected: true, engine: 'local-engine-1' },
      { name: 'Workbox test', local: false, kind: 'ssh', connected: true, engine: null },
      { name: 'Offline box', local: false, kind: 'ssh', connected: false, engine: 'stale-id' }
    ],
    records: [
      {
        id: 'codex',
        entityId: 'codex/',
        machine: 'local-engine-1',
        displayName: 'Codex',
        authState: 'signed_in',
        installation: 'installed',
        installed: true,
        adapter: 'codex-acp',
        adapterVersion: '2.12.1',
        models: [{ id: 'gpt-5', name: 'GPT-5' }],
        methods: [],
        reason: null,
        checkedMs: 1234,
        icon: 'icons/square-terminal.svg',
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      }
    ],
    agentsByMachine: {
      local: [{ id: 'codex', name: 'Codex', accountContext: '', providerTargetId: 'codex/', icon: 'icons/square-terminal.svg' }],
      'Workbox test': [{ id: 'codex', name: 'Codex', accountContext: '', providerTargetId: 'codex/' }],
      'Offline box': [{ id: 'codex', name: 'Codex', accountContext: '', providerTargetId: 'codex/' }]
    },
    localInstalledAdapters: { 'codex-acp': '2.12.1' },
    disabledIds: new Set()
  });

  assert.equal(entries.length, 1);
  const codex = entries[0];
  assert.equal(codex.icon, 'icons/square-terminal.svg');
  assert.equal(codex.hosts.length, 3);
  assert.equal(codex.hosts[0].engineMachine, 'local-engine-1');
  assert.equal(codex.hosts[0].state, 'signed_in');

  // Connected remote without mirrored engine must stay null (never "Workbox test")
  assert.equal(codex.hosts[1].engineMachine, null);
  assert.equal(codex.hosts[1].state, 'syncing');

  // Disconnected remote must stay null and report offline
  assert.equal(codex.hosts[2].engineMachine, null);
  assert.equal(codex.hosts[2].state, 'offline');
});

test('disabling a provider reflects cleanly in summary without deleting hosts', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-1',
    machines: [],
    records: [],
    agentsByMachine: {
      local: [{ id: 'antigravity', name: 'Antigravity', accountContext: '', providerTargetId: 'antigravity/', icon: 'icons/rocket.svg' }]
    },
    localInstalledAdapters: {},
    disabledIds: new Set(['antigravity'])
  });

  assert.equal(entries.length, 1);
  assert.equal(entries[0].enabled, false);
  assert.equal(entries[0].summaryText, 'Off · hidden from chat');
  assert.equal(entries[0].hosts.length, 1);
});

test('reachable remote resolves engine via remoteEngineIds and shows both hosts signed in cleanly', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-engine',
    localMachineLabel: 'This Mac',
    machines: [
      { name: 'local', local: true, kind: 'local', reachable: true },
      { name: 'Workbox test', local: false, kind: 'remote', reachable: true }
    ],
    remoteEngineIds: { 'Workbox test': 'remote-engine-42' },
    records: [
      {
        id: 'antigravity',
        entityId: 'antigravity/',
        machine: 'local-engine',
        displayName: 'Antigravity',
        authState: 'signed_in',
        installation: 'installed',
        installed: true,
        adapter: 'Antigravity ACP Server',
        adapterVersion: '1.5.14',
        models: [],
        methods: [],
        reason: null,
        checkedMs: 100,
        icon: 'icons/antigravity.svg',
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      },
      {
        id: 'antigravity',
        entityId: 'antigravity/',
        machine: 'remote-engine-42',
        displayName: 'Antigravity',
        authState: 'signed_in',
        installation: 'installed',
        installed: true,
        adapter: 'Antigravity ACP Server',
        adapterVersion: '1.5.20',
        models: [],
        methods: [],
        reason: null,
        checkedMs: 200,
        icon: 'icons/antigravity.svg',
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      }
    ],
    agentsByMachine: {
      local: [{ id: 'antigravity', name: 'Antigravity', accountContext: '', providerTargetId: 'antigravity/' }],
      'Workbox test': [{ id: 'antigravity', name: 'Antigravity', accountContext: '', providerTargetId: 'antigravity/' }]
    },
    localInstalledAdapters: {},
    disabledIds: new Set()
  });

  assert.equal(entries.length, 1);
  assert.equal(entries[0].hosts[1].connected, true);
  assert.equal(entries[0].hosts[1].engineMachine, 'remote-engine-42');
  assert.equal(entries[0].hosts[1].state, 'signed_in');
  assert.equal(entries[0].summaryText, 'Signed in · This Mac & Workbox test');
});

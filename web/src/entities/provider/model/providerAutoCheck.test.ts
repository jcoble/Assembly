import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { EngineCommandResultDto } from '@/shared/api';
import { ProviderAutoCheckCoordinator } from './providerAutoCheck.ts';
import type { ProviderRecord } from './providerRecord.ts';

function makeRecord(overrides: Partial<ProviderRecord> = {}): ProviderRecord {
  return {
    id: 'codex',
    entityId: 'codex/',
    machine: 'machine-1',
    displayName: 'Codex',
    authState: 'unverified',
    installation: 'installed',
    installed: true,
    adapter: 'codex-acp',
    adapterVersion: '1.0.0',
    models: [],
    methods: [],
    reason: null,
    checkedMs: null,
    icon: null,
    accountContext: '',
    targetId: 'codex/',
    version: 3,
    facts: null,
    raw: {},
    ...overrides
  };
}

test('recovers after version_conflict when providers snapshot later supplies current version', async () => {
  const calls: number[] = [];
  const results: EngineCommandResultDto[] = [
    { applied: false, error: 'version_conflict', version: 3 },
    { applied: true, version: 4 }
  ];

  const coordinator = new ProviderAutoCheckCoordinator({
    checkProvider: async ({ expectedVersion }) => {
      calls.push(expectedVersion);
      return results.shift() ?? { applied: true, version: expectedVersion + 1 };
    }
  });

  // Catalog arrived before providers snapshot -> submits expectedVersion 0 and gets version_conflict.
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0]);

  // Repeated call at the same rejected version does not spin in a tight loop.
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0]);

  // Providers snapshot arrives with unverified record at version 3 -> retries and succeeds.
  const unverified = makeRecord({ version: 3, checkedMs: null });
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: unverified });
  assert.deepEqual(calls, [0, 3]);

  // Once applied, subsequent calls do not re-trigger auto-check.
  await coordinator.ensureChecked({
    machine: 'machine-1',
    entityId: 'codex/',
    record: makeRecord({ version: 4, checkedMs: null })
  });
  assert.deepEqual(calls, [0, 3]);
});

test('retries automatically when snapshot arrives while stale version 0 check is still in flight', async () => {
  const calls: number[] = [];
  let resolveFirst!: (result: EngineCommandResultDto) => void;
  const firstPromise = new Promise<EngineCommandResultDto>((resolve) => {
    resolveFirst = resolve;
  });
  let currentRecord: ProviderRecord | null = null;

  const coordinator = new ProviderAutoCheckCoordinator({
    getRecord: () => currentRecord,
    checkProvider: async ({ expectedVersion }) => {
      calls.push(expectedVersion);
      if (calls.length === 1) return await firstPromise;
      return { applied: true, version: expectedVersion + 1 };
    }
  });

  const firstRun = coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0]);

  // Snapshot arrives while the first check is still in flight.
  currentRecord = makeRecord({ version: 3, checkedMs: null });
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: currentRecord });
  assert.deepEqual(calls, [0]);

  // First check resolves with version_conflict; coordinator immediately follows up with version 3.
  resolveFirst({ applied: false, error: 'version_conflict', version: 3 });
  await firstRun;
  assert.deepEqual(calls, [0, 3]);
});

test('does not retry after version_conflict when snapshot shows provider is already checked', async () => {
  const calls: number[] = [];
  let currentRecord: ProviderRecord | null = null;

  const coordinator = new ProviderAutoCheckCoordinator({
    getRecord: () => currentRecord,
    checkProvider: async ({ expectedVersion }) => {
      calls.push(expectedVersion);
      currentRecord = makeRecord({ version: 3, authState: 'signed_in', checkedMs: 1700000000000 });
      return { applied: false, error: 'version_conflict', version: 3 };
    }
  });

  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0]);

  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: currentRecord });
  assert.deepEqual(calls, [0]);
});

test('reopening a machine watch clears rejected targets so unapplied checks can retry', async () => {
  const calls: number[] = [];
  let nextResult: EngineCommandResultDto = { applied: false, error: 'unavailable', version: 0 };

  const coordinator = new ProviderAutoCheckCoordinator({
    checkProvider: async ({ expectedVersion }) => {
      calls.push(expectedVersion);
      return nextResult;
    }
  });

  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0]);

  // Reopening Settings calls watchMachine -> clearRejectedForMachine.
  nextResult = { applied: true, version: 1 };
  coordinator.clearRejectedForMachine('machine-1');
  await coordinator.ensureChecked({ machine: 'machine-1', entityId: 'codex/', record: null });
  assert.deepEqual(calls, [0, 0]);
});

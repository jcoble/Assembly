import assert from 'node:assert/strict';
import test from 'node:test';
import type { ProjectActionDefinition, ProjectActionRunRecord } from './projectActionDefinitions.ts';
import { startOrReplaceProjectAction, stopLiveRunsForAction } from './projectActionRunner.ts';

const SAMPLE_ACTION: ProjectActionDefinition = {
  id: 'act-dev',
  name: 'Dev server',
  script: 'pnpm dev',
  cwd: '/workspace/app'
};

test('startOrReplaceProjectAction closes an existing live PTY before starting a replacement', async () => {
  const calls: string[] = [];
  const runs: Record<string, ProjectActionRunRecord> = {
    'term-old': {
      ownedId: 'term-old',
      stackId: 'act-dev',
      startedAt: 100,
      exited: false,
      exitCode: null,
      signal: null
    },
    'term-other': {
      ownedId: 'term-other',
      stackId: 'act-other',
      startedAt: 200,
      exited: false,
      exitCode: null,
      signal: null
    }
  };

  const result = await startOrReplaceProjectAction(SAMPLE_ACTION, () => runs, {
    async stopTerminal(terminalId) {
      calls.push(`stop:${terminalId}`);
    },
    async startTerminal(cwd, command) {
      calls.push(`start:${cwd}:${command}`);
      return { id: 'term-new', exitCode: null };
    },
    isAbortError: () => false,
    now: () => 500
  });

  if (!result) assert.fail('expected non-null run result');
  assert.deepEqual(calls, ['stop:term-old', 'start:/workspace/app:pnpm dev']);
  assert.equal(result.nextRuns['term-old'], undefined);
  assert.deepEqual(result.nextRuns['term-other'], runs['term-other']);
  assert.deepEqual(result.nextRuns['term-new'], {
    ownedId: 'term-new',
    stackId: 'act-dev',
    startedAt: 500,
    exited: false,
    exitCode: null,
    signal: null
  });
});

test('startOrReplaceProjectAction skips stop when the prior run already exited and tolerates already-closed errors', async () => {
  const calls: string[] = [];
  const exitedRuns: Record<string, ProjectActionRunRecord> = {
    'term-exited': {
      ownedId: 'term-exited',
      stackId: 'act-dev',
      startedAt: 100,
      exited: true,
      exitCode: 0,
      signal: null
    }
  };

  await startOrReplaceProjectAction(SAMPLE_ACTION, () => exitedRuns, {
    async stopTerminal(terminalId) {
      calls.push(`stop:${terminalId}`);
    },
    async startTerminal() {
      calls.push('start');
      return { id: 'term-next', exitCode: null };
    },
    isAbortError: () => false
  });
  assert.deepEqual(calls, ['start']);

  const liveRuns: Record<string, ProjectActionRunRecord> = {
    'term-stale': {
      ownedId: 'term-stale',
      stackId: 'act-dev',
      startedAt: 100,
      exited: false,
      exitCode: null,
      signal: null
    }
  };
  const retryCalls: string[] = [];
  await startOrReplaceProjectAction(SAMPLE_ACTION, () => liveRuns, {
    async stopTerminal(terminalId) {
      retryCalls.push(`stop:${terminalId}`);
      throw new Error('terminal_missing');
    },
    async startTerminal() {
      retryCalls.push('start');
      return { id: 'term-fresh', exitCode: null };
    },
    isAbortError: () => false
  });
  assert.deepEqual(retryCalls, ['stop:term-stale', 'start']);
});

test('stopLiveRunsForAction rethrows abort errors without swallowing cancellation', async () => {
  const abortError = new Error('aborted');
  const runs: Record<string, ProjectActionRunRecord> = {
    'term-live': {
      ownedId: 'term-live',
      stackId: 'act-dev',
      startedAt: 100,
      exited: false,
      exitCode: null,
      signal: null
    }
  };

  await assert.rejects(
    stopLiveRunsForAction(runs, 'act-dev', {
      async stopTerminal() {
        throw abortError;
      },
      isAbortError: (err) => err === abortError
    }),
    /aborted/
  );
});

test('startOrReplaceProjectAction closes a newly spawned PTY if disposed while startTerminal was in flight', async () => {
  const calls: string[] = [];
  let cancelled = false;

  const result = await startOrReplaceProjectAction(SAMPLE_ACTION, () => ({}), {
    async stopTerminal(terminalId) {
      calls.push(`stop:${terminalId}`);
    },
    async startTerminal() {
      calls.push('start');
      // Simulate store.dispose() happening while startTerminal was awaiting the backend.
      cancelled = true;
      return { id: 'term-orphaned', exitCode: null };
    },
    isAbortError: () => false,
    isCancelled: () => cancelled
  });

  assert.equal(result, null);
  assert.deepEqual(calls, ['start', 'stop:term-orphaned']);
});

test('startOrReplaceProjectAction does not spawn a replacement if disposed before startTerminal runs', async () => {
  const calls: string[] = [];
  let cancelled = false;
  const runs: Record<string, ProjectActionRunRecord> = {
    'term-old': {
      ownedId: 'term-old',
      stackId: 'act-dev',
      startedAt: 100,
      exited: false,
      exitCode: null,
      signal: null
    }
  };

  const result = await startOrReplaceProjectAction(SAMPLE_ACTION, () => runs, {
    async stopTerminal(terminalId) {
      calls.push(`stop:${terminalId}`);
      cancelled = true;
    },
    async startTerminal() {
      calls.push('start');
      return { id: 'term-should-not-start', exitCode: null };
    },
    isAbortError: () => false,
    isCancelled: () => cancelled
  });

  assert.equal(result, null);
  assert.deepEqual(calls, ['stop:term-old']);
});

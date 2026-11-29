import assert from 'node:assert/strict';
import test from 'node:test';
import type { FileOwnershipDto, FileSaveResultDto } from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import {
  createCodeEditorFileIoCoordinator,
  type CoordinatedFileReadResult
} from './codeEditorFileIoCoordinator.ts';

function makeScope() {
  let controller = new AbortController();
  let disposed = false;
  return {
    get signal() {
      return controller.signal;
    },
    next() {
      controller.abort();
      controller = new AbortController();
      if (disposed) controller.abort();
      return controller.signal;
    },
    dispose() {
      disposed = true;
      controller.abort();
    }
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

const TARGET: WorkbenchTarget = {
  kind: 'session',
  machine: 'local',
  sessionId: 'sess-1',
  projectId: 'proj-1',
  checkoutRoot: '/repo'
};

const OWNER: FileOwnershipDto = {
  checkoutRoot: '/repo',
  machine: 'local'
} as FileOwnershipDto;

test('overlapping reads for the same file abort the earlier slow read and discard stale content', async () => {
  const gates = [deferred<CoordinatedFileReadResult>(), deferred<CoordinatedFileReadResult>()];
  const signals: AbortSignal[] = [];

  const io = createCodeEditorFileIoCoordinator({
    createScope: makeScope,
    isAbort: () => false,
    readOverSocket: async ({ signal }) => {
      const idx = signals.length;
      signals.push(signal);
      return await gates[idx].promise;
    },
    saveOverSocket: async (): Promise<FileSaveResultDto> => ({
      state: 'saved',
      revision: 'rev-2',
      error: null
    })
  });

  const first = io.readFile({ key: '/repo/a.ts', target: TARGET, relativePath: 'a.ts' });
  const second = io.readFile({ key: '/repo/a.ts', target: TARGET, relativePath: 'a.ts' });

  assert.equal(signals[0].aborted, true, 'superseded read must be aborted');
  assert.equal(signals[1].aborted, false, 'latest read signal must stay live');

  // Resolve the newer read first, then the slower stale read.
  gates[1].resolve({ content: 'fresh', size: 5, revision: 'rev-2', lineCount: 1, binary: false, owner: OWNER });
  gates[0].resolve({ content: 'stale', size: 5, revision: 'rev-1', lineCount: 1, binary: false, owner: OWNER });

  const [r1, r2] = await Promise.all([first, second]);
  assert.equal(r1.status, 'aborted', 'stale read must never surface stale content');
  assert.equal(r2.status, 'loaded');
  if (r2.status === 'loaded') {
    assert.equal(r2.result.content, 'fresh');
    assert.equal(r2.result.revision, 'rev-2');
  }
  io.dispose();
});

test('chunked save forwards expectedRevision & expectedOwner, reports conflicts cleanly, and aborts on dispose', async () => {
  const seen: Array<{ expectedRevision: string; expectedOwner?: FileOwnershipDto | null }> = [];
  const slowGate = deferred<FileSaveResultDto>();
  const capturedSignals: AbortSignal[] = [];
  let callIndex = 0;

  const io = createCodeEditorFileIoCoordinator({
    createScope: makeScope,
    isAbort: () => false,
    readOverSocket: async () => ({
      content: 'ok',
      size: 2,
      revision: 'rev-1',
      lineCount: 1,
      binary: false,
      owner: OWNER
    }),
    saveOverSocket: async (args): Promise<FileSaveResultDto> => {
      seen.push({ expectedRevision: args.expectedRevision, expectedOwner: args.expectedOwner });
      callIndex += 1;
      if (callIndex === 1) {
        return {
          state: 'conflict',
          revision: null,
          error: { code: 'conflict', message: 'Changed externally' }
        };
      }
      capturedSignals.push(args.signal);
      return await slowGate.promise;
    }
  });

  const conflict = await io.saveFile({
    key: '/repo/a.ts',
    target: TARGET,
    relativePath: 'a.ts',
    content: 'edited',
    expectedRevision: 'rev-1',
    expectedOwner: OWNER
  });
  assert.equal(conflict.status, 'conflict');
  assert.equal(seen[0].expectedRevision, 'rev-1');
  assert.equal(seen[0].expectedOwner, OWNER);

  const pendingSave = io.saveFile({
    key: '/repo/a.ts',
    target: TARGET,
    relativePath: 'a.ts',
    content: 'edited-2',
    expectedRevision: 'rev-2',
    expectedOwner: OWNER
  });
  io.dispose();
  assert.equal(capturedSignals[0]?.aborted, true, 'dispose must abort in-flight chunked save');
  slowGate.resolve({ state: 'saved', revision: 'rev-3', error: null });
  const abortedResult = await pendingSave;
  assert.equal(abortedResult.status, 'aborted');
});

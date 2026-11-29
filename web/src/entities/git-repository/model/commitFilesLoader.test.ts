import assert from 'node:assert/strict';
import test from 'node:test';
import { createCommitFilesLoader, type CommitFilesLoadEntry } from './commitFilesLoader.ts';

test('commitFilesLoader keeps independent scopes across overlapping commits A and B without stranding loading=true', async () => {
  const byCommit: Record<string, CommitFilesLoadEntry<string>> = {};
  const expanded = new Set<string>(['sha-a', 'sha-b']);
  const signals = new Map<string, AbortSignal>();
  const resolvers = new Map<string, (files: string[]) => void>();

  const loader = createCommitFilesLoader<string>({
    createEntry: (sha) => byCommit[sha] ?? { files: [], loading: false, loaded: false, error: '' },
    getEntry: (sha) => byCommit[sha],
    setEntry: (sha, entry) => {
      byCommit[sha] = entry;
    },
    isExpanded: (sha) => expanded.has(sha),
    getRevisionKey: () => 'repo-1:1',
    readFiles: (sha, signal) => {
      signals.set(sha, signal);
      return new Promise<string[]>((resolve, reject) => {
        signal.addEventListener('abort', () => reject(new Error('aborted')), { once: true });
        resolvers.set(sha, resolve);
      });
    },
    isAbortError: (err) => err instanceof Error && err.message === 'aborted',
    desktopOnlyMessage: 'desktop only',
    formatError: (err) => String(err)
  });

  const loadA = loader.load('sha-a');
  const loadB = loader.load('sha-b');

  // Expanding B must NOT abort A.
  assert.equal(signals.get('sha-a')?.aborted, false);
  assert.equal(signals.get('sha-b')?.aborted, false);
  assert.equal(byCommit['sha-a'].loading, true);
  assert.equal(byCommit['sha-b'].loading, true);

  // Resolve B first, then A.
  resolvers.get('sha-b')?.(['src/b.ts']);
  await loadB;
  assert.equal(byCommit['sha-b'].loading, false);
  assert.equal(byCommit['sha-b'].loaded, true);
  assert.deepEqual(byCommit['sha-b'].files, ['src/b.ts']);
  assert.equal(signals.get('sha-a')?.aborted, false);

  resolvers.get('sha-a')?.(['src/a.ts']);
  await loadA;
  assert.equal(byCommit['sha-a'].loading, false);
  assert.equal(byCommit['sha-a'].loaded, true);
  assert.deepEqual(byCommit['sha-a'].files, ['src/a.ts']);

  // Aborting an in-flight commit clears entry.loading so re-expanding can reload cleanly.
  expanded.add('sha-c');
  const loadC = loader.load('sha-c');
  assert.equal(byCommit['sha-c'].loading, true);
  loader.abort('sha-c');
  await loadC;
  assert.equal(signals.get('sha-c')?.aborted, true);
  assert.equal(byCommit['sha-c'].loading, false);
  assert.equal(byCommit['sha-c'].loaded, false);
});

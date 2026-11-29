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

test('commitFilesLoader populates files and clears loading when store wraps entries in a Svelte 5 $state Proxy', async () => {
  const byCommit: Record<string, CommitFilesLoadEntry<string>> = {};
  const proxyWrites: Array<{ sha: string; prop: string | symbol; value: unknown }> = [];
  const expanded = new Set<string>(['sha-proxied', 'sha-error', 'sha-aborted']);
  const revision = 1;

  const loader = createCommitFilesLoader<string>({
    createEntry: (sha) => byCommit[sha] ?? { files: [], loading: false, loaded: false, error: '' },
    getEntry: (sha) => byCommit[sha],
    setEntry: (sha, entry) => {
      // Simulate Svelte 5 `$state` wrapping plain objects in a Proxy so `getEntry(sha) !== entry`.
      byCommit[sha] = new Proxy(entry, {
        set(target, prop, value, receiver) {
          proxyWrites.push({ sha, prop, value });
          return Reflect.set(target, prop, value, receiver);
        }
      });
    },
    isExpanded: (sha) => expanded.has(sha),
    getRevisionKey: () => `repo-1:${revision}`,
    async readFiles(sha, signal) {
      if (sha === 'sha-error') throw new Error('git show failed');
      if (sha === 'sha-aborted') {
        return await new Promise<string[]>((_resolve, reject) => {
          signal.addEventListener('abort', () => reject(new Error('aborted')), { once: true });
        });
      }
      return ['src/main.ts', 'README.md'];
    },
    isAbortError: (err) => err instanceof Error && err.message === 'aborted',
    desktopOnlyMessage: 'desktop only',
    formatError: (err) => (err instanceof Error ? err.message : String(err))
  });

  await loader.load('sha-proxied');
  assert.deepEqual(byCommit['sha-proxied'].files, ['src/main.ts', 'README.md']);
  assert.equal(byCommit['sha-proxied'].loaded, true);
  assert.equal(byCommit['sha-proxied'].loading, false);
  assert.equal(byCommit['sha-proxied'].error, '');
  assert.ok(
    proxyWrites.some((w) => w.sha === 'sha-proxied' && w.prop === 'loaded' && w.value === true),
    'mutations must go through the proxied store entry for Svelte 5 reactivity'
  );
  assert.ok(
    proxyWrites.some((w) => w.sha === 'sha-proxied' && w.prop === 'loading' && w.value === false),
    'finally must clear loading through the proxied store entry'
  );

  // Error path must also write error and clear loading through the proxy.
  await loader.load('sha-error');
  assert.equal(byCommit['sha-error'].loading, false);
  assert.equal(byCommit['sha-error'].loaded, false);
  assert.equal(byCommit['sha-error'].error, 'git show failed');

  // Aborted load must still clear loading through the proxy without leaving it wedged.
  const abortedLoad = loader.load('sha-aborted');
  assert.equal(byCommit['sha-aborted'].loading, true);
  loader.abort('sha-aborted');
  await abortedLoad;
  assert.equal(byCommit['sha-aborted'].loading, false);
  assert.equal(byCommit['sha-aborted'].loaded, false);
});

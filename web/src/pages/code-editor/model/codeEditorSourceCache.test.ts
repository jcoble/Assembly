import assert from 'node:assert/strict';
import test from 'node:test';
import { createReferenceCountBatcher } from './codeEditorReferenceCountBatcher.ts';
import {
  CODE_LENS_REFERENCE_COUNT_CACHE_MS,
  createSourceIntelligenceCache,
  EXTERNAL_PREVIEW_CACHE_LIMIT
} from './codeEditorSourceCache.ts';
import type { SourcePreview, SourceReferenceCountResult } from './codeEditorTypes.ts';

function makePreview(path: string, content = `export const file = '${path}';`): SourcePreview {
  const fileName = path.split('/').pop() ?? path;
  return {
    path,
    relativePath: fileName,
    fileName,
    language: 'typescript',
    byteCount: content.length,
    content,
    lineCount: 1,
    revision: `rev-${fileName}`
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

test('createSourceIntelligenceCache caps external previews at 12 with LRU promotion and path normalization', () => {
  assert.equal(EXTERNAL_PREVIEW_CACHE_LIMIT, 12);
  assert.equal(CODE_LENS_REFERENCE_COUNT_CACHE_MS, 15 * 60 * 1_000);

  const cache = createSourceIntelligenceCache();

  // Store 12 previews, starting with a non-normalized key for file-1.
  cache.rememberPreview(' /repo/file-1.ts/ ', makePreview('/repo/file-1.ts'));
  for (let i = 2; i <= 12; i += 1) {
    const path = `/repo/file-${i}.ts`;
    cache.rememberPreview(path, makePreview(path));
  }
  assert.equal(cache.previewCount, 12);

  // Reading file-1 via normalized path must hit and promote it to MRU without growing the cache.
  const hit = cache.getPreview('/repo/file-1.ts');
  assert.equal(hit?.path, '/repo/file-1.ts');
  assert.equal(cache.previewCount, 12);

  // Adding a 13th preview must evict file-2 (now LRU) while retaining promoted file-1 and file-13.
  cache.rememberPreview('/repo/file-13.ts', makePreview('/repo/file-13.ts'));
  assert.equal(cache.previewCount, 12);
  assert.equal(cache.getPreview('/repo/file-2.ts'), undefined, 'least-recently-used preview must be evicted');
  assert.equal(cache.getPreview('/repo/file-1.ts')?.path, '/repo/file-1.ts', 'promoted preview must survive');
  assert.equal(cache.getPreview('/repo/file-13.ts')?.path, '/repo/file-13.ts');

  // Non-finite previewLimit falls back safely to 12; zero limit retains nothing.
  const nanCache = createSourceIntelligenceCache({ previewLimit: Number.NaN });
  for (let i = 1; i <= 14; i += 1) {
    const path = `/repo/nan-${i}.ts`;
    nanCache.rememberPreview(path, makePreview(path));
  }
  assert.equal(nanCache.previewCount, 12);

  const zeroCache = createSourceIntelligenceCache({ previewLimit: 0 });
  zeroCache.rememberPreview('/repo/zero.ts', makePreview('/repo/zero.ts'));
  assert.equal(zeroCache.previewCount, 0);
  assert.equal(zeroCache.getPreview('/repo/zero.ts'), undefined);
});

test('createSourceIntelligenceCache expires reference counts at 15 minutes instead of 24 hours', async () => {
  let nowMs = 1_000_000;
  let lookupCalls = 0;
  let currentCount = 4;

  const cache = createSourceIntelligenceCache({ now: () => nowMs });
  const batcher = createReferenceCountBatcher({
    memory: cache.countStore.drawer(() => '/repo', '__project__'),
    maxCount: 1_000,
    async countReferences(symbolNames): Promise<SourceReferenceCountResult> {
      lookupCalls += 1;
      return {
        counts: Object.fromEntries(symbolNames.map((name) => [name, currentCount])),
        approximate: false,
        scannedFiles: 10,
        elapsedMs: 12
      };
    }
  });

  const initial = await batcher.count('Alpha');
  assert.deepEqual(initial, { count: 4, atLeast: false });
  assert.equal(lookupCalls, 1);

  cache.countStore.remember('/repo', '/repo/a.ts', '10:Alpha', { count: 4, atLeast: false });

  // At 14m 59s, both batcher memory and per-file countStore entries must still hit cache.
  nowMs += 14 * 60 * 1_000 + 59 * 1_000;
  currentCount = 7;
  assert.deepEqual(await batcher.count('Alpha'), { count: 4, atLeast: false });
  assert.equal(lookupCalls, 1, 'count must stay cached before 15 minutes');
  assert.deepEqual(cache.countStore.get('/repo', '/repo/a.ts', '10:Alpha'), { count: 4, atLeast: false });

  // At 15m 00s, entries must expire cleanly and trigger a fresh lookup.
  nowMs += 1_000;
  assert.equal(
    cache.countStore.get('/repo', '/repo/a.ts', '10:Alpha'),
    undefined,
    'per-file count must expire at 15 minutes'
  );
  assert.deepEqual(await batcher.count('Alpha'), { count: 7, atLeast: false });
  assert.equal(lookupCalls, 2, 'expired batcher count must refresh at 15 minutes');
});

test('releasePreview and invalidatePreview release targeted file state while invalidateAll and batcher.forget clear all and cancel in-flight counts', async () => {
  const cache = createSourceIntelligenceCache();
  const projectRoot = '/repo';

  cache.rememberPreview('/repo/a.ts', makePreview('/repo/a.ts'));
  cache.rememberPreview('/repo/b.ts', makePreview('/repo/b.ts'));
  cache.rememberPreview('/repo/c.ts', makePreview('/repo/c.ts'));
  cache.countStore.remember(projectRoot, '/repo/a.ts', '1:SymA', { count: 1, atLeast: false });
  cache.countStore.remember(projectRoot, '/repo/b.ts', '2:SymB', { count: 2, atLeast: false });
  cache.countStore.remember(projectRoot, '/repo/c.ts', '3:SymC', { count: 3, atLeast: false });

  // releasePreview must normalize path and drop only the targeted file's preview and counts.
  cache.releasePreview(projectRoot, ' /repo/a.ts/ ');
  assert.equal(cache.previewCount, 2);
  assert.equal(cache.getPreview('/repo/a.ts'), undefined);
  assert.equal(cache.countStore.get(projectRoot, '/repo/a.ts', '1:SymA'), undefined);
  assert.equal(cache.getPreview('/repo/b.ts')?.path, '/repo/b.ts');
  assert.deepEqual(cache.countStore.get(projectRoot, '/repo/b.ts', '2:SymB'), { count: 2, atLeast: false });

  // invalidatePreview must likewise clear only the targeted file.
  cache.invalidatePreview(projectRoot, '/repo/b.ts/');
  assert.equal(cache.previewCount, 1);
  assert.equal(cache.getPreview('/repo/b.ts'), undefined);
  assert.equal(cache.countStore.get(projectRoot, '/repo/b.ts', '2:SymB'), undefined);
  assert.equal(cache.getPreview('/repo/c.ts')?.path, '/repo/c.ts');
  assert.deepEqual(cache.countStore.get(projectRoot, '/repo/c.ts', '3:SymC'), { count: 3, atLeast: false });

  // Start an in-flight batcher lookup, then mirror clearCaches() via cache.invalidateAll() + batcher.forget().
  const inFlight = deferred<SourceReferenceCountResult | null>();
  const batcher = createReferenceCountBatcher({
    memory: cache.countStore.drawer(() => projectRoot, '__project__'),
    maxCount: 1_000,
    countReferences: () => inFlight.promise
  });

  const pendingPromise = batcher.count('PendingSymbol');
  cache.invalidateAll();
  batcher.forget();

  assert.equal(cache.previewCount, 0);
  assert.equal(cache.getPreview('/repo/c.ts'), undefined);
  assert.equal(cache.countStore.get(projectRoot, '/repo/c.ts', '3:SymC'), undefined);

  inFlight.resolve({
    counts: { PendingSymbol: 9 },
    approximate: false,
    scannedFiles: 3,
    elapsedMs: 4
  });
  assert.equal(await pendingPromise, null, 'stale in-flight batcher generation must be discarded');
  assert.equal(
    cache.countStore.get(projectRoot, '__project__', 'PendingSymbol'),
    undefined,
    'cancelled in-flight count must not repopulate countStore'
  );
});

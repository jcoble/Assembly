/**
 * Bounded LRU external preview cache and TTL reference-count store for `pages/code-editor/`.
 * Zero runtime `@/` alias imports so retention, LRU, and expiry tests run directly under `node --test`.
 */

import {
  createReferenceCountStore,
  type ReferenceCountStore
} from './codeEditorReferenceCountBatcher.ts';
import { normalizeEditorPath, type SourcePreview } from './codeEditorTypes.ts';

export const EXTERNAL_PREVIEW_CACHE_LIMIT = 12;
export const CODE_LENS_REFERENCE_COUNT_CACHE_MS = 15 * 60 * 1_000;

export interface SourceIntelligenceCacheOptions {
  previewLimit?: number;
  countCacheMs?: number;
  now?: () => number;
}

export interface SourceIntelligenceCache {
  readonly previewCount: number;
  readonly countStore: ReferenceCountStore;
  getPreview(path: string): SourcePreview | undefined;
  rememberPreview(path: string, preview: SourcePreview): void;
  invalidatePreview(projectRoot: string | null, path: string): void;
  releasePreview(projectRoot: string | null, path: string): void;
  invalidateAll(): void;
}

export function createSourceIntelligenceCache(
  options: SourceIntelligenceCacheOptions = {}
): SourceIntelligenceCache {
  const rawPreviewLimit = options.previewLimit ?? EXTERNAL_PREVIEW_CACHE_LIMIT;
  const previewLimit = Number.isFinite(rawPreviewLimit)
    ? Math.max(0, Math.trunc(rawPreviewLimit))
    : EXTERNAL_PREVIEW_CACHE_LIMIT;
  const rawCountCacheMs = options.countCacheMs ?? CODE_LENS_REFERENCE_COUNT_CACHE_MS;
  const countCacheMs = Number.isFinite(rawCountCacheMs)
    ? Math.max(0, rawCountCacheMs)
    : CODE_LENS_REFERENCE_COUNT_CACHE_MS;

  const externalPreviewCache = new Map<string, SourcePreview>();
  const countStore = createReferenceCountStore({
    cacheMs: countCacheMs,
    now: options.now
  });

  function forgetFile(projectRoot: string | null, path: string): void {
    const key = normalizeEditorPath(path);
    if (!key) return;
    externalPreviewCache.delete(key);
    countStore.forgetFile(projectRoot, key);
  }

  return {
    get previewCount() {
      return externalPreviewCache.size;
    },
    get countStore() {
      return countStore;
    },
    getPreview(path: string): SourcePreview | undefined {
      const key = normalizeEditorPath(path);
      if (!key) return undefined;
      const cached = externalPreviewCache.get(key);
      if (!cached) return undefined;
      externalPreviewCache.delete(key);
      externalPreviewCache.set(key, cached);
      return cached;
    },
    rememberPreview(path: string, preview: SourcePreview): void {
      const key = normalizeEditorPath(path);
      if (!key || previewLimit === 0) return;
      externalPreviewCache.delete(key);
      externalPreviewCache.set(key, preview);
      while (externalPreviewCache.size > previewLimit) {
        const oldest = externalPreviewCache.keys().next().value;
        if (oldest === undefined) break;
        externalPreviewCache.delete(oldest);
      }
    },
    invalidatePreview(projectRoot: string | null, path: string): void {
      forgetFile(projectRoot, path);
    },
    releasePreview(projectRoot: string | null, path: string): void {
      forgetFile(projectRoot, path);
    },
    invalidateAll(): void {
      externalPreviewCache.clear();
      countStore.forgetEverything();
    }
  };
}

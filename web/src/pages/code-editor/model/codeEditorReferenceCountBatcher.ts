/**
 * Reference-count memory, batcher, and bounded-concurrency semantic scheduler.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/editor/referenceCountBatcher.ts`.
 */

import type { SourceReferenceCountResult } from './codeEditorTypes';

export interface CodeLensCount {
  count: number;
  atLeast: boolean;
}

export interface RememberedCount {
  value: CodeLensCount;
  countedAt: number;
}

export interface CountMemory {
  get(key: string): CodeLensCount | undefined;
  remember(key: string, value: CodeLensCount): void;
  forget(): void;
  readonly size: number;
}

export interface CountMemoryOptions {
  cacheMs: number;
  now?: () => number;
}

export function createCountMemory(options: CountMemoryOptions): CountMemory {
  const now = options.now ?? Date.now;
  const remembered = new Map<string, RememberedCount>();

  return {
    get(key: string): CodeLensCount | undefined {
      const entry = remembered.get(key);
      if (!entry) return undefined;
      if (now() - entry.countedAt >= options.cacheMs) {
        remembered.delete(key);
        return undefined;
      }
      return entry.value;
    },
    remember(key: string, value: CodeLensCount): void {
      remembered.set(key, { value, countedAt: now() });
    },
    forget(): void {
      remembered.clear();
    },
    get size(): number {
      return remembered.size;
    }
  };
}

export interface ReferenceCountBatcherOptions {
  countReferences(symbolNames: string[]): Promise<SourceReferenceCountResult | null>;
  memory: CountMemory;
  maxCount: number;
}

export interface ReferenceCountBatcher {
  count(symbolName: string): Promise<CodeLensCount | null>;
  forget(): void;
}

export function countFromResult(
  result: SourceReferenceCountResult | null,
  symbolName: string,
  maxCount: number
): CodeLensCount | null {
  const counted = result?.counts?.[symbolName];
  if (typeof counted !== 'number') return null;
  const partial = result?.approximate === true;
  if (partial && counted === 0) return null;
  const shown = Math.min(counted, maxCount);
  return { count: shown, atLeast: partial || shown < counted };
}

export function createReferenceCountBatcher(
  options: ReferenceCountBatcherOptions
): ReferenceCountBatcher {
  const memory = options.memory;
  const pending = new Map<string, Promise<CodeLensCount | null>>();
  let generation = 0;

  async function askForSymbol(symbolName: string): Promise<CodeLensCount | null> {
    const startedIn = generation;
    let result: SourceReferenceCountResult | null;
    try {
      result = await options.countReferences([symbolName]);
    } catch {
      result = null;
    }
    if (startedIn !== generation) return null;
    const count = countFromResult(result, symbolName, options.maxCount);
    if (count !== null) memory.remember(symbolName, count);
    return count;
  }

  async function trackPendingSymbolRequest(symbolName: string): Promise<CodeLensCount | null> {
    try {
      return await askForSymbol(symbolName);
    } finally {
      pending.delete(symbolName);
    }
  }

  return {
    async count(symbolName: string): Promise<CodeLensCount | null> {
      const remembered = memory.get(symbolName);
      if (remembered !== undefined) return remembered;
      const existing = pending.get(symbolName);
      if (existing) return await existing;
      const request = trackPendingSymbolRequest(symbolName);
      pending.set(symbolName, request);
      return await request;
    },
    forget(): void {
      generation += 1;
      pending.clear();
      memory.forget();
    }
  };
}

export interface SemanticReferenceCountSchedulerOptions {
  countFor(key: string): Promise<CodeLensCount | null>;
  onCounted(key: string, count: CodeLensCount | null): void;
  maxInFlight: number;
}

export interface SemanticReferenceCountScheduler {
  request(keys: string[]): void;
  clear(): void;
  readonly inFlight: number;
  readonly waiting: number;
}

export function createSemanticReferenceCountScheduler(
  options: SemanticReferenceCountSchedulerOptions
): SemanticReferenceCountScheduler {
  let generation = 0;
  let queue: string[] = [];
  let asked = new Set<string>();
  let running = 0;

  async function runSemanticCount(key: string, startedIn: number): Promise<void> {
    let count: CodeLensCount | null;
    try {
      count = await options.countFor(key);
    } catch {
      count = null;
    }
    try {
      running -= 1;
      if (startedIn === generation) {
        asked.delete(key);
        options.onCounted(key, count);
      }
    } finally {
      startWhatWeCan();
    }
  }

  function startWhatWeCan(): void {
    while (running < options.maxInFlight && queue.length > 0) {
      const key = queue.shift();
      if (key === undefined) return;
      const startedIn = generation;
      running += 1;
      void runSemanticCount(key, startedIn);
    }
  }

  return {
    request(keys: string[]): void {
      for (const key of keys) {
        if (asked.has(key)) continue;
        asked.add(key);
        queue.push(key);
      }
      startWhatWeCan();
    },
    clear(): void {
      generation += 1;
      queue = [];
      asked = new Set();
    },
    get inFlight(): number {
      return running;
    },
    get waiting(): number {
      return queue.length;
    }
  };
}

export interface ReferenceCountStoreOptions {
  cacheMs: number;
  now?: () => number;
}

export interface ReferenceCountStore {
  get(project: string | null, file: string, key: string): CodeLensCount | undefined;
  remember(project: string | null, file: string, key: string, value: CodeLensCount): void;
  forgetFile(project: string | null, file: string): void;
  forgetProject(project: string | null): void;
  forgetEverything(): void;
  drawer(whichProject: () => string | null, file: string): CountMemory;
}

export function createReferenceCountStore(
  options: ReferenceCountStoreOptions
): ReferenceCountStore {
  const now = options.now ?? Date.now;
  const noProject = 'no project';
  const projects = new Map<string, Map<string, Map<string, RememberedCount>>>();
  const drawerFor = (project: string | null) => project ?? noProject;

  const store: ReferenceCountStore = {
    get(project, file, key) {
      const symbols = projects.get(drawerFor(project))?.get(file);
      const entry = symbols?.get(key);
      if (!entry) return undefined;
      if (now() - entry.countedAt >= options.cacheMs) {
        symbols?.delete(key);
        return undefined;
      }
      return entry.value;
    },
    remember(project, file, key, value) {
      const drawer = drawerFor(project);
      let files = projects.get(drawer);
      if (!files) {
        files = new Map();
        projects.set(drawer, files);
      }
      let symbols = files.get(file);
      if (!symbols) {
        symbols = new Map();
        files.set(file, symbols);
      }
      symbols.set(key, { value, countedAt: now() });
    },
    forgetFile(project, file) {
      projects.get(drawerFor(project))?.delete(file);
    },
    forgetProject(project) {
      projects.delete(drawerFor(project));
    },
    forgetEverything() {
      projects.clear();
    },
    drawer(whichProject, file) {
      return {
        get: (key) => store.get(whichProject(), file, key),
        remember: (key, value) => store.remember(whichProject(), file, key, value),
        forget: () => store.forgetFile(whichProject(), file),
        get size(): number {
          return projects.get(drawerFor(whichProject()))?.get(file)?.size ?? 0;
        }
      };
    }
  };

  return store;
}

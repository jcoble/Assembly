export interface ExpectedSourceRecord {
  machine: string;
  generation: number;
  routeMachine: string | null;
}

export interface ExpectedSourceCacheDeps {
  resolveRemote: (routeMachine: string, signal?: AbortSignal) => Promise<ExpectedSourceRecord>;
  getLocalMachine: () => string | null;
  resolveLocal: (signal?: AbortSignal) => Promise<ExpectedSourceRecord>;
}

export interface ExpectedSourceResolveOptions {
  signal?: AbortSignal;
  forceRefresh?: boolean;
  /**
   * Project-scoped `.NET` PR reads/operations (`ProjectPullRequestReads` / `GitOperations`)
   * ALWAYS require a non-null `ExpectedSource`, including `{ machine: localEngine, generation: 0, routeMachine: null }`
   * for local projects. Session-scoped local calls leave `requireLocal: false` and return `null`.
   */
  requireLocal?: boolean;
}

export function isSourceChangedError(error: unknown): boolean {
  if (!error) return false;
  if (typeof error === 'string') return /\bsource_changed\b/i.test(error);
  if (typeof error === 'object') {
    const code = (error as { code?: unknown }).code;
    if (code === 'source_changed') return true;
    const message = (error as { message?: unknown }).message;
    if (typeof message === 'string' && /\bsource_changed\b/i.test(message)) return true;
  }
  return false;
}

export function createExpectedSourceCache(deps: ExpectedSourceCacheDeps) {
  const remoteCache = new Map<string, ExpectedSourceRecord>();
  const epochs = new Map<string, number>();
  let globalEpoch = 0;

  function currentEpoch(routeMachine: string): number {
    return globalEpoch + (epochs.get(routeMachine) ?? 0);
  }

  function clear(routeMachine?: string | null): void {
    if (routeMachine && routeMachine !== 'local') {
      remoteCache.delete(routeMachine);
      epochs.set(routeMachine, (epochs.get(routeMachine) ?? 0) + 1);
      return;
    }
    remoteCache.clear();
    globalEpoch += 1;
  }

  async function resolveForMachine(
    machine: string | null | undefined,
    options: ExpectedSourceResolveOptions = {}
  ): Promise<ExpectedSourceRecord | null> {
    const isLocal = !machine || machine === 'local';
    if (isLocal) {
      if (!options.requireLocal) return null;
      const localMachine = deps.getLocalMachine();
      if (localMachine) {
        return { machine: localMachine, generation: 0, routeMachine: null };
      }
      return await deps.resolveLocal(options.signal);
    }

    if (!options.forceRefresh) {
      const cached = remoteCache.get(machine);
      if (cached) return cached;
    }

    const observedEpoch = currentEpoch(machine);
    const resolved = await deps.resolveRemote(machine, options.signal);
    if (!options.signal?.aborted && currentEpoch(machine) === observedEpoch) {
      remoteCache.set(machine, resolved);
    }
    return resolved;
  }

  function invalidateIfStale(error: unknown, routeMachine?: string | null): boolean {
    if (!isSourceChangedError(error)) return false;
    clear(routeMachine);
    return true;
  }

  return {
    resolveForMachine,
    clear,
    invalidateIfStale
  };
}

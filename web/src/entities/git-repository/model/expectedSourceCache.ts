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

type SettledRecord =
  | { ok: true; value: ExpectedSourceRecord }
  | { ok: false; error: unknown };

interface InFlightResolve {
  epoch: number;
  controller: AbortController;
  waiters: number;
  settled: boolean;
  outcome: Promise<SettledRecord>;
}

function createAbortError(signal?: AbortSignal): unknown {
  if (signal?.reason instanceof Error) return signal.reason;
  return new DOMException('Aborted', 'AbortError');
}

async function awaitWithSignal(
  entry: InFlightResolve,
  onRelease: () => void,
  signal?: AbortSignal
): Promise<ExpectedSourceRecord> {
  if (signal?.aborted) {
    throw createAbortError(signal);
  }
  entry.waiters += 1;
  let released = false;
  const release = (): void => {
    if (released) return;
    released = true;
    entry.waiters = Math.max(0, entry.waiters - 1);
    onRelease();
  };
  signal?.addEventListener('abort', release, { once: true });
  try {
    const result = await entry.outcome;
    if (signal?.aborted) throw createAbortError(signal);
    if (!result.ok) throw result.error;
    return result.value;
  } finally {
    signal?.removeEventListener('abort', release);
    release();
  }
}

export function createExpectedSourceCache(deps: ExpectedSourceCacheDeps) {
  const remoteCache = new Map<string, ExpectedSourceRecord>();
  const inFlightRemote = new Map<string, InFlightResolve>();
  let inFlightLocal: InFlightResolve | null = null;
  const epochs = new Map<string, number>();
  let globalEpoch = 0;

  function currentEpoch(routeMachine: string): number {
    return globalEpoch + (epochs.get(routeMachine) ?? 0);
  }

  function clear(routeMachine?: string | null): void {
    if (routeMachine && routeMachine !== 'local') {
      remoteCache.delete(routeMachine);
      inFlightRemote.delete(routeMachine);
      epochs.set(routeMachine, (epochs.get(routeMachine) ?? 0) + 1);
      return;
    }
    remoteCache.clear();
    inFlightRemote.clear();
    inFlightLocal = null;
    globalEpoch += 1;
  }

  function startShared(
    observedEpoch: number,
    run: (signal: AbortSignal) => Promise<ExpectedSourceRecord>,
    onSettled: (entry: InFlightResolve) => void
  ): InFlightResolve {
    const controller = new AbortController();
    const entry: InFlightResolve = {
      epoch: observedEpoch,
      controller,
      waiters: 0,
      settled: false,
      outcome: Promise.resolve({ ok: false, error: null })
    };
    entry.outcome = (async (): Promise<SettledRecord> => {
      try {
        const value = await run(controller.signal);
        return { ok: true, value };
      } catch (error) {
        return { ok: false, error };
      } finally {
        entry.settled = true;
        onSettled(entry);
      }
    })();
    return entry;
  }

  function resolveLocalShared(signal?: AbortSignal): Promise<ExpectedSourceRecord> {
    if (signal?.aborted) return Promise.reject(createAbortError(signal));
    let entry = inFlightLocal;
    if (!entry || entry.epoch !== globalEpoch) {
      entry = startShared(
        globalEpoch,
        (innerSignal) => deps.resolveLocal(innerSignal),
        (done) => {
          if (inFlightLocal === done) inFlightLocal = null;
        }
      );
      inFlightLocal = entry;
    }
    const activeEntry = entry;
    return awaitWithSignal(
      activeEntry,
      () => {
        if (!activeEntry.settled && activeEntry.waiters === 0) {
          if (inFlightLocal === activeEntry) inFlightLocal = null;
          activeEntry.controller.abort();
        }
      },
      signal
    );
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
      return await resolveLocalShared(options.signal);
    }

    if (options.signal?.aborted) {
      throw createAbortError(options.signal);
    }

    if (options.forceRefresh) {
      remoteCache.delete(machine);
      inFlightRemote.delete(machine);
    } else {
      const cached = remoteCache.get(machine);
      if (cached) return cached;
    }

    const observedEpoch = currentEpoch(machine);
    let entry = inFlightRemote.get(machine);
    if (!entry || entry.epoch !== observedEpoch) {
      entry = startShared(
        observedEpoch,
        async (innerSignal) => {
          const resolved = await deps.resolveRemote(machine, innerSignal);
          if (!innerSignal.aborted && currentEpoch(machine) === observedEpoch) {
            remoteCache.set(machine, resolved);
          }
          return resolved;
        },
        (done) => {
          if (inFlightRemote.get(machine) === done) inFlightRemote.delete(machine);
        }
      );
      inFlightRemote.set(machine, entry);
    }

    const activeEntry = entry;
    return await awaitWithSignal(
      activeEntry,
      () => {
        if (!activeEntry.settled && activeEntry.waiters === 0) {
          if (inFlightRemote.get(machine) === activeEntry) inFlightRemote.delete(machine);
          activeEntry.controller.abort();
        }
      },
      options.signal
    );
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

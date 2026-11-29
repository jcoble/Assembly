export interface AbortScope {
  readonly signal: AbortSignal;
  next: () => AbortSignal;
  dispose: () => void;
}

export function createAbortScope(): AbortScope {
  let controller = new AbortController();
  let disposed = false;
  return {
    get signal(): AbortSignal {
      return controller.signal;
    },
    next(): AbortSignal {
      controller.abort();
      controller = new AbortController();
      if (disposed) controller.abort();
      return controller.signal;
    },
    dispose(): void {
      disposed = true;
      controller.abort();
    }
  };
}

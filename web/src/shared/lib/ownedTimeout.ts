export interface OwnedTimeout {
  schedule: (ms: number, fn: () => void) => void;
  cancel: () => void;
  readonly active: boolean;
}

export function createOwnedTimeout(): OwnedTimeout {
  let timer: ReturnType<typeof setTimeout> | null = null;
  return {
    schedule(ms: number, fn: () => void) {
      if (timer !== null) {
        clearTimeout(timer);
        timer = null;
      }
      timer = setTimeout(() => {
        timer = null;
        fn();
      }, ms);
    },
    cancel() {
      if (timer !== null) {
        clearTimeout(timer);
        timer = null;
      }
    },
    get active(): boolean {
      return timer !== null;
    }
  };
}

export function afterNextFrame(fn: () => void): () => void {
  let cancelled = false;
  const id = requestAnimationFrame(() => {
    if (!cancelled) fn();
  });
  return () => {
    cancelled = true;
    cancelAnimationFrame(id);
  };
}

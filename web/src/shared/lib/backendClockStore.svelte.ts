import { subscribeClock } from '@/shared/api';

class BackendClockStore {
  nowMs = $state<number>(Date.now());
  #refCount = 0;
  #unsub: (() => void) | null = null;

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = subscribeClock((event) => {
        if (event.type === 'state' && event.items.length > 0) {
          this.#applyTick(event.items[0].item);
        } else if (event.type === 'change') {
          this.#applyTick(event.item);
        }
      });
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
      }
    };
  }

  #applyTick(raw: unknown): void {
    if (typeof raw === 'number') {
      this.nowMs = raw;
      return;
    }
    if (raw && typeof raw === 'object') {
      const obj = raw as Record<string, unknown>;
      const ms = obj.now ?? obj.unixMs ?? obj.nowMs ?? obj.ms ?? obj.timestamp;
      if (typeof ms === 'number') {
        this.nowMs = ms;
      } else if (typeof obj.iso === 'string') {
        const parsed = Date.parse(obj.iso);
        if (!Number.isNaN(parsed)) this.nowMs = parsed;
      }
    }
  }
}

export const backendClockStore = new BackendClockStore();

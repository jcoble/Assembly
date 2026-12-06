import { subscribeSessions } from '@/shared/api';
import { normalizeSessionSummary, type SessionSummary } from './sessionSummary';

class SessionDirectoryStore {
  #byId = $state.raw<Map<string, SessionSummary>>(new Map());
  error = $state<string | null>(null);
  #refCount = 0;
  #unsub: (() => void) | null = null;
  readonly #initialLoadListeners = new Set<(sessions: SessionSummary[]) => void>();

  get list(): SessionSummary[] {
    return [...this.#byId.values()];
  }

  getById(id: string): SessionSummary | null {
    return this.#byId.get(id) ?? null;
  }

  onStateLoaded(listener: (sessions: SessionSummary[]) => void): () => void {
    this.#initialLoadListeners.add(listener);
    if (this.#byId.size > 0) listener(this.list);
    return () => this.#initialLoadListeners.delete(listener);
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = subscribeSessions((event) => {
        if (event.type === 'state') {
          const next = new Map<string, SessionSummary>();
          for (const entry of event.items) {
            if (!entry.item) continue;
            const normalized = normalizeSessionSummary(entry.key, entry.item);
            if (normalized) next.set(normalized.id, normalized);
          }
          this.#byId = next;
          this.error = null;
          const list = [...next.values()];
          for (const listener of this.#initialLoadListeners) listener(list);
        } else if (event.type === 'change') {
          const next = new Map(this.#byId);
          if (event.item === null || event.item === undefined) {
            next.delete(event.key);
          } else {
            const normalized = normalizeSessionSummary(event.key, event.item);
            if (normalized) next.set(normalized.id, normalized);
          }
          this.#byId = next;
        } else if (event.type === 'error') {
          this.error = event.message;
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
}

export const sessionDirectoryStore = new SessionDirectoryStore();

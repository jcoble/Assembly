import { fetchProjectsList, isSocketAbort, subscribeProjectsRevision } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import type { ProjectRecord } from './projectRecord';

class ProjectDirectoryStore {
  list = $state<ProjectRecord[]>([]);
  loaded = $state<boolean>(false);
  error = $state<string | null>(null);
  #refCount = 0;
  #unsub: (() => void) | null = null;
  #reads = createAbortScope();

  getById(id: string): ProjectRecord | null {
    return this.list.find((p) => p.id === id) ?? null;
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#reads = createAbortScope();
      this.#unsub = subscribeProjectsRevision((event) => {
        if (event.type === 'state' || event.type === 'change') {
          void this.reload();
        } else if (event.type === 'error') {
          this.error = event.message;
        }
      });
      void this.reload();
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
        this.#reads.dispose();
      }
    };
  }

  async reload(): Promise<void> {
    if (this.#refCount === 0) return;
    const signal = this.#reads.next();
    try {
      const res = await fetchProjectsList({ limit: 100 }, { signal, key: 'projects:list' });
      if (signal.aborted || this.#refCount === 0) return;
      this.list = res.projects ?? [];
      this.loaded = true;
      this.error = null;
    } catch (err) {
      if (signal.aborted || this.#refCount === 0) return;
      if (!isSocketAbort(err)) {
        this.error = err instanceof Error ? err.message : String(err);
      }
    }
  }
}

export const projectDirectoryStore = new ProjectDirectoryStore();

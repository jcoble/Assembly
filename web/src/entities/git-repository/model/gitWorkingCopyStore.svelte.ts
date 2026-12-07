import { fetchGitStatus, isSocketAbort } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { workbenchTargetKey, workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';
import type { GitWorkingCopyStatus } from './gitStatusEntry';

class GitWorkingCopyStore {
  #byTarget = $state.raw<Map<string, GitWorkingCopyStatus>>(new Map());
  loadingKey = $state<string | null>(null);
  error = $state<string | null>(null);
  #reads = createAbortScope();

  statusFor(target: WorkbenchTarget | null): GitWorkingCopyStatus | null {
    if (!target) return null;
    return this.#byTarget.get(workbenchTargetKey(target)) ?? null;
  }

  applyStatus(target: WorkbenchTarget, status: GitWorkingCopyStatus): void {
    const next = new Map(this.#byTarget);
    next.set(workbenchTargetKey(target), status);
    this.#byTarget = next;
    this.error = null;
  }

  async refresh(target: WorkbenchTarget): Promise<GitWorkingCopyStatus | null> {
    const targetKey = workbenchTargetKey(target);
    const signal = this.#reads.next();
    this.loadingKey = targetKey;
    try {
      const status = await fetchGitStatus(workbenchTargetSessionField(target), {
        signal,
        key: `git:status:${targetKey}`
      });
      if (signal.aborted) return null;
      this.applyStatus(target, status);
      return status;
    } catch (err) {
      if (signal.aborted) return null;
      if (!isSocketAbort(err)) {
        this.error = err instanceof Error ? err.message : String(err);
      }
      return null;
    } finally {
      if (this.loadingKey === targetKey) this.loadingKey = null;
    }
  }

  dispose(): void {
    this.#reads.dispose();
  }
}

export const gitWorkingCopyStore = new GitWorkingCopyStore();

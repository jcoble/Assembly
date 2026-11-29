/**
 * Owned async browser for folder listing and path existence validation in ProjectsFolderPickerDialog.
 * Cancels superseded in-flight calls via AbortScope so stale responses never overwrite newer state.
 */

import type { AbortScope } from '@/shared/lib';

export interface ProjectFolderListing {
  path: string;
  directories: string[];
  truncated: boolean;
}

export interface ProjectFolderCheck {
  path: string;
  machine: string;
  exists: boolean;
}

export type FolderListOutcome =
  | { status: 'ok'; listing: ProjectFolderListing }
  | { status: 'error'; message: string }
  | { status: 'aborted' };

export type FolderCheckOutcome =
  | { status: 'ok'; result: ProjectFolderCheck }
  | { status: 'error'; message: string }
  | { status: 'aborted' };

export interface ProjectFolderBrowserDeps {
  listFolders: (args: { machine: string; path: string }, signal: AbortSignal) => Promise<ProjectFolderListing>;
  checkFolderExists: (args: { machine: string; path: string }, signal: AbortSignal) => Promise<{ exists: boolean }>;
  createScope: () => AbortScope;
  isAbort?: (error: unknown) => boolean;
}

export interface ProjectFolderBrowser {
  list: (machine: string, folder: string) => Promise<FolderListOutcome>;
  check: (machine: string, requested: string, resolved: string) => Promise<FolderCheckOutcome>;
  cancelCheck: () => void;
  dispose: () => void;
}

function defaultIsAbort(error: unknown): boolean {
  return error instanceof Error && error.name === 'AbortError';
}

function describeBrowserError(error: unknown): string {
  if (error instanceof Error) return error.message;
  if (error && typeof error === 'object' && 'message' in error) {
    return String((error as { message: unknown }).message);
  }
  return String(error);
}

export function createProjectFolderBrowser(deps: ProjectFolderBrowserDeps): ProjectFolderBrowser {
  const listScope = deps.createScope();
  const checkScope = deps.createScope();
  const isAbort = deps.isAbort ?? defaultIsAbort;
  let disposed = false;

  return {
    async list(machine: string, folder: string): Promise<FolderListOutcome> {
      if (disposed) return { status: 'aborted' };
      const signal = listScope.next();
      try {
        const listing = await deps.listFolders({ machine, path: folder }, signal);
        if (disposed || signal.aborted) return { status: 'aborted' };
        return { status: 'ok', listing };
      } catch (error) {
        if (disposed || signal.aborted || isAbort(error)) return { status: 'aborted' };
        return { status: 'error', message: describeBrowserError(error) };
      }
    },

    async check(machine: string, requested: string, resolved: string): Promise<FolderCheckOutcome> {
      if (disposed) return { status: 'aborted' };
      const signal = checkScope.next();
      try {
        const res = await deps.checkFolderExists({ machine, path: resolved }, signal);
        if (disposed || signal.aborted) return { status: 'aborted' };
        return { status: 'ok', result: { path: requested, machine, exists: res.exists } };
      } catch (error) {
        if (disposed || signal.aborted || isAbort(error)) return { status: 'aborted' };
        return { status: 'error', message: describeBrowserError(error) };
      }
    },

    cancelCheck(): void {
      if (!disposed) checkScope.next();
    },

    dispose(): void {
      disposed = true;
      listScope.dispose();
      checkScope.dispose();
    }
  };
}

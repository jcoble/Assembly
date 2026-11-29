/**
 * Owned async refresh controller for the Worktrees panel.
 * Cancels superseded in-flight reads via AbortScope and drops stale results after every await.
 */

import type { AbortScope } from '@/shared/lib';
import type { WorkbenchTarget } from '@/shared/routing';
import type { ProjectWorktree, WorktreeRepositorySummary } from './worktreeRecord';

export type WorktreeRefreshOutcome =
  | { status: 'ok'; worktrees: ProjectWorktree[]; repositories: WorktreeRepositorySummary[] }
  | { status: 'unavailable'; reason: string }
  | { status: 'error'; message: string }
  | { status: 'aborted' };

export interface WorktreeRefreshDeps {
  fetchWorktrees: (
    target: WorkbenchTarget,
    repoName: string,
    signal: AbortSignal
  ) => Promise<ProjectWorktree[] | null>;
  fetchSummaries: (
    target: WorkbenchTarget,
    checkoutPath: string,
    signal: AbortSignal
  ) => Promise<WorktreeRepositorySummary[]>;
  remoteUnlinkedMessage: string;
  createScope: () => AbortScope;
  isAbort?: (error: unknown) => boolean;
  formatError?: (error: unknown) => string;
}

export interface WorktreeRefreshController {
  run: (args: {
    target: WorkbenchTarget;
    root: string;
    repoName: string;
  }) => Promise<WorktreeRefreshOutcome>;
  cancel: () => void;
  dispose: () => void;
}

export interface WorktreeActivationDeps<
  TInput extends { target: WorkbenchTarget | null; root: string | null; connected?: boolean }
> {
  isActivated: () => boolean;
  targetKey: (target: WorkbenchTarget) => string;
  applyInput: (input: TInput) => void;
  refresh: () => void;
  cancel?: () => void;
}

export interface WorktreeActivator<
  TInput extends { target: WorkbenchTarget | null; root: string | null; connected?: boolean }
> {
  activate: (input: TInput) => boolean;
  reset: () => void;
}

/**
 * Gates backend worktree refreshes strictly on `(target, root)` while still
 * applying every input update reactively so rail session state changes update
 * `worktreeManager.sessions` in memory without causing RPC storms.
 * Disconnecting invalidates the loaded key and cancels in-flight reads so
 * reconnecting restarts the load cleanly for the same target and root.
 */
export function createWorktreeActivator<
  TInput extends { target: WorkbenchTarget | null; root: string | null; connected?: boolean }
>(deps: WorktreeActivationDeps<TInput>): WorktreeActivator<TInput> {
  let loadedKey: string | null = null;

  return {
    activate(input): boolean {
      const connected = input.connected ?? true;
      const firstTime = !deps.isActivated();
      if (!connected && !input.target && firstTime) {
        loadedKey = null;
        deps.cancel?.();
        return false;
      }
      deps.applyInput(input);
      if (!connected) {
        loadedKey = null;
        deps.cancel?.();
        return false;
      }
      const targetPart = input.target ? deps.targetKey(input.target) : '';
      const key = `${targetPart}|${input.root ?? ''}`;
      if (!firstTime && key === loadedKey) return false;
      loadedKey = key;
      deps.refresh();
      return true;
    },

    reset(): void {
      loadedKey = null;
    }
  };
}

function defaultIsAbort(error: unknown): boolean {
  return error instanceof Error && error.name === 'AbortError';
}

function defaultFormatError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export function createWorktreeRefreshController(
  deps: WorktreeRefreshDeps
): WorktreeRefreshController {
  const scope = deps.createScope();
  const isAbort = deps.isAbort ?? defaultIsAbort;
  const formatError = deps.formatError ?? defaultFormatError;
  let disposed = false;

  return {
    async run(args): Promise<WorktreeRefreshOutcome> {
      if (disposed) return { status: 'aborted' };
      const signal = scope.next();

      let worktrees: ProjectWorktree[] | null;
      try {
        worktrees = await deps.fetchWorktrees(args.target, args.repoName, signal);
      } catch (error) {
        if (disposed || signal.aborted || isAbort(error)) return { status: 'aborted' };
        return { status: 'error', message: `Could not read the worktrees: ${formatError(error)}` };
      }

      if (disposed || signal.aborted) return { status: 'aborted' };
      if (worktrees === null) {
        return { status: 'unavailable', reason: deps.remoteUnlinkedMessage };
      }

      let repositories: WorktreeRepositorySummary[] = [];
      try {
        repositories = await deps.fetchSummaries(args.target, args.root, signal);
      } catch (error) {
        if (disposed || signal.aborted || isAbort(error)) return { status: 'aborted' };
        repositories = [];
      }

      if (disposed || signal.aborted) return { status: 'aborted' };
      return { status: 'ok', worktrees, repositories };
    },

    cancel(): void {
      if (!disposed) scope.next();
    },

    dispose(): void {
      disposed = true;
      scope.dispose();
    }
  };
}

import {
  resolveSessionSource,
  socketConnectionStore,
  type ExpectedSourceDto
} from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import { createExpectedSourceCache, isSourceChangedError } from './expectedSourceCache';

const sourceCache = createExpectedSourceCache({
  getLocalMachine: () => socketConnectionStore.localEngineMachine,
  resolveLocal: (signal) => resolveSessionSource(null, { signal, key: 'git:source:local' }),
  resolveRemote: (routeMachine, signal) =>
    resolveSessionSource(routeMachine, { signal, key: `git:source:${routeMachine}` })
});

// Any WebSocket reconnect may follow a remote mirror generation advance; flush cached sources.
socketConnectionStore.onReconnected(() => {
  sourceCache.clear();
});

export { isSourceChangedError };

export function clearExpectedSourceCache(routeMachine?: string | null): void {
  sourceCache.clear(routeMachine);
}

export function invalidateExpectedSourceIfStale(
  error: unknown,
  routeMachine?: string | null
): boolean {
  return sourceCache.invalidateIfStale(error, routeMachine);
}

/**
 * Resolves the `.NET` `ExpectedSource` required for remote session `git/*` calls.
 * Local sessions and folder-views do not require `expectedSource` and return `null`.
 */
export async function resolveExpectedSourceForTarget(
  target: WorkbenchTarget | null,
  signal?: AbortSignal
): Promise<ExpectedSourceDto | null> {
  if (!target || target.kind !== 'session') return null;
  return await sourceCache.resolveForMachine(target.machine, { signal, requireLocal: false });
}

/**
 * Resolves the owning `.NET` `ExpectedSource` required for project-scoped PR reads and actions
 * (`PullRequestsFeature` / `ProjectPullRequestReads` / `GitOperations`).
 * Always returns a non-null `ExpectedSource`: `{ machine: localEngine, generation: 0, routeMachine: null }`
 * for local projects and the resolved remote generation for remote projects.
 */
export async function resolveExpectedSourceForProject(
  projectMachine: string | null | undefined,
  signal?: AbortSignal
): Promise<ExpectedSourceDto | null> {
  return await sourceCache.resolveForMachine(projectMachine ?? 'local', {
    signal,
    requireLocal: true
  });
}

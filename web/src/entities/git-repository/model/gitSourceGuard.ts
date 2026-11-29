import { resolveSessionSource, type ExpectedSourceDto } from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';

const sourceCache = new Map<string, ExpectedSourceDto>();

export function clearExpectedSourceCache(routeMachine?: string): void {
  if (routeMachine) sourceCache.delete(routeMachine);
  else sourceCache.clear();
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
  if (!target.machine || target.machine === 'local') return null;
  const cached = sourceCache.get(target.machine);
  if (cached) return cached;
  const resolved = await resolveSessionSource(target.machine, {
    signal,
    key: `git:source:${target.machine}`
  });
  sourceCache.set(target.machine, resolved);
  return resolved;
}

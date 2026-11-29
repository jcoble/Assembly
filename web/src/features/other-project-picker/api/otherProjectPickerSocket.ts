/**
 * Live `.NET` WebSocket helpers for `OtherProjectPicker`:
 * - `projects/worktrees` for every visible project
 * - typed `backendGap()` for creating a new session straight from a viewed folder
 */

import { backendGap, fetchProjectWorktrees, isSocketAbort, type WorktreeDto } from '@/shared/api';
import type { ProjectRecord } from '@/entities/project';

/**
 * Loads worktrees for each project concurrently; a project whose remote is unreachable
 * or has no Git repo simply falls back to showing its project root.
 */
export async function fetchWorktreesForProjects(
  projects: readonly ProjectRecord[],
  signal?: AbortSignal
): Promise<Record<string, WorktreeDto[]>> {
  const result: Record<string, WorktreeDto[]> = {};
  await Promise.all(
    projects.map(async (project) => {
      if (signal?.aborted) return;
      try {
        const res = await fetchProjectWorktrees(project.id, {
          signal,
          key: `other-project-picker:worktrees:${project.id}`
        });
        if (!signal?.aborted) {
          result[project.id] = res.worktrees ?? [];
        }
      } catch (error) {
        if (signal?.aborted || isSocketAbort(error)) return;
        result[project.id] = [];
      }
    })
  );
  return result;
}

/** Starting a brand-new session directly in a viewed project folder from the picker. */
export async function startNewSessionInViewedFolder(
  _projectId: string,
  _folder: string,
  _machine: string
): Promise<never> {
  return backendGap(
    'otherProjectPicker',
    'newSessionHere',
    'shell/components/OpenOtherProject.svelte'
  );
}

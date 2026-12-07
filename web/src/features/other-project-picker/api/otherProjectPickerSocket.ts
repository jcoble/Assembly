/**
 * Live `.NET` WebSocket helpers for `OtherProjectPicker`:
 * - `projects/worktrees` for every visible project
 * - native host `new_session` launch for starting a session in a viewed folder
 */

import { fetchProjectWorktrees, isSocketAbort, type WorktreeDto } from '@/shared/api';
import { openNativeNewSession } from '@/shared/native-host';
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

/** Opens the native new-session composer preselected to the viewed project and folder. */
export function startNewSessionInViewedFolder(
  projectId: string,
  folder: string,
  _machine: string
): void {
  openNativeNewSession(projectId, folder);
}

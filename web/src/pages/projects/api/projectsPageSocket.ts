/**
 * Page-scoped .NET WebSocket adapters for Projects registry mutations
 * (rename, pin, change root folder, remove, and atomic removeWithSessions).
 * Project creation and folder browsing now live in `features/project-setup`.
 */

import { projectDirectoryStore } from '@/entities/project';
import {
  pinProject,
  removeProject,
  removeProjectWithSessions,
  renameProject,
  setProjectRoot
} from '@/shared/api';

export async function renameRegisteredProject(
  id: string,
  title: string,
  signal?: AbortSignal
): Promise<void> {
  await renameProject(id, title, { signal });
  await projectDirectoryStore.reload();
}

export async function toggleRegisteredProjectPin(
  id: string,
  pinned: boolean,
  signal?: AbortSignal
): Promise<void> {
  await pinProject(id, pinned, { signal });
  await projectDirectoryStore.reload();
}

export async function changeRegisteredProjectRoot(
  id: string,
  path: string,
  signal?: AbortSignal
): Promise<void> {
  await setProjectRoot(id, path, { signal });
  await projectDirectoryStore.reload();
}

export async function removeRegisteredProject(id: string, signal?: AbortSignal): Promise<void> {
  await removeProject(id, false, { signal });
  await projectDirectoryStore.reload();
}

/** Atomically removes a project and deletes all of its sessions via `.NET` `projects/removeWithSessions`. */
export async function removeRegisteredProjectWithSessions(
  id: string,
  signal?: AbortSignal
): Promise<string[]> {
  const result = await removeProjectWithSessions(id, { signal });
  await projectDirectoryStore.reload();
  return result.deletedSessionIds;
}

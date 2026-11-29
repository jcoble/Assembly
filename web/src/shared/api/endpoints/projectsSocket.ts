import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface ProjectDto {
  id: string;
  machine: string;
  rootPath: string;
  title: string;
  repoKey?: string | null;
  pinnedAt?: number | null;
  removedAt?: number | null;
  createdAt?: number | null;
  lastUsedAt?: number | null;
}

export interface WorktreeDto {
  path: string;
  branch?: string | null;
  head?: string | null;
  isMain?: boolean;
  isBare?: boolean;
  isDirty?: boolean;
  unpushed?: number | boolean;
  locked?: boolean;
  prunable?: boolean;
  headSubject?: string | null;
  headCommittedAt?: number | null;
}

export interface FolderInspectionDto {
  rootPath: string;
  title: string;
  repoKey?: string | null;
  isGit: boolean;
  commonDir?: string | null;
  unborn?: boolean;
}

/** Subscribes to the .NET `projects` revision topic. */
export function subscribeProjectsRevision(
  listener: (event: TopicEvent<{ revision: number }>) => void
): () => void {
  return socketClient.subscribe<{ revision: number }>('projects', listener);
}

export async function fetchProjectsList(
  args: { filter?: string; machine?: string; after?: unknown; limit?: number } = {},
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ projects: ProjectDto[]; next?: unknown }> {
  return await socketClient.call('projects', 'list', { ...args }, options);
}

export async function fetchProjectRecentParent(
  machine: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ path?: string | null }> {
  return await socketClient.call('projects', 'recentParent', { machine }, options);
}

/** Note: .NET ProjectPathArgs requires a non-empty machine (send 'local' for local machine). */
export async function fetchProjectFolders(
  args: { machine: string; path: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ path: string; directories: string[]; truncated: boolean }> {
  return await socketClient.call('projects', 'folders', args, options);
}

export async function inspectProject(projectId: string, options: { signal?: AbortSignal } = {}): Promise<FolderInspectionDto> {
  return await socketClient.call('projects', 'inspect', { projectId }, options);
}

export async function fetchProjectRefs(
  args: { projectId: string; checkoutPath?: string; filter?: string; after?: unknown; limit?: number },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<Record<string, unknown>> {
  return await socketClient.call('projects', 'refs', { ...args }, options);
}

export async function fetchProjectWorktrees(
  projectId: string,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ worktrees: WorktreeDto[] }> {
  return await socketClient.call('projects', 'worktrees', { projectId }, options);
}

/** Note: .NET ProjectPathArgs requires a non-empty machine (send 'local' for local machine). */
export async function addProject(
  args: { machine: string; path: string },
  options: { signal?: AbortSignal } = {}
): Promise<{ project: ProjectDto; inspection: FolderInspectionDto; alreadyExisted: boolean }> {
  return await socketClient.call('projects', 'add', args, options);
}

export async function renameProject(id: string, title: string, options: { signal?: AbortSignal } = {}): Promise<{ project: ProjectDto }> {
  return await socketClient.call('projects', 'rename', { id, title }, options);
}

export async function pinProject(id: string, pinned: boolean, options: { signal?: AbortSignal } = {}): Promise<{ project: ProjectDto }> {
  return await socketClient.call('projects', 'pin', { id, pinned }, options);
}

export async function setProjectRoot(
  id: string,
  path: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ project: ProjectDto; inspection: FolderInspectionDto }> {
  return await socketClient.call('projects', 'setRoot', { id, path }, options);
}

export async function removeProject(
  id: string,
  onlyIfEmpty = false,
  options: { signal?: AbortSignal } = {}
): Promise<{ project: ProjectDto }> {
  return await socketClient.call('projects', 'remove', { id, onlyIfEmpty }, options);
}

export async function listLocalFolders(path: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ path: string; directories: string[]; truncated: boolean }> {
  return await socketClient.call('folders', 'list', { path }, options);
}

export async function inspectLocalFolder(path: string, options: { signal?: AbortSignal } = {}): Promise<FolderInspectionDto> {
  return await socketClient.call('folders', 'inspect', { path }, options);
}

export async function listSessionWorktrees(session: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ worktrees: WorktreeDto[] }> {
  return await socketClient.call('worktrees', 'list', { session }, options);
}

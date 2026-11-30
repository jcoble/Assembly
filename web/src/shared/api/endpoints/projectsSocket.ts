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

export async function removeProjectWithSessions(
  id: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ project: ProjectDto; deletedSessionIds: string[] }> {
  return await socketClient.call('projects', 'removeWithSessions', { id }, options);
}

export async function pickNativeFolder(
  initialPath: string | null = null,
  options: { signal?: AbortSignal } = {}
): Promise<{ path: string | null }> {
  return await socketClient.call(
    'projects',
    'pickNativeFolder',
    initialPath ? { initialPath } : {},
    options
  );
}

export async function listLocalFolders(path: string, options: { signal?: AbortSignal; key?: string } = {}): Promise<{ path: string; directories: string[]; truncated: boolean }> {
  return await socketClient.call('folders', 'list', { path }, options);
}

export async function inspectLocalFolder(path: string, options: { signal?: AbortSignal } = {}): Promise<FolderInspectionDto> {
  return await socketClient.call('folders', 'inspect', { path }, options);
}

export interface WorktreeTargetSourceDto {
  machine: string;
  generation: number;
  routeMachine: string | null;
}

export async function listSessionWorktrees(
  session: string,
  options: { signal?: AbortSignal; key?: string; expectedSource?: WorktreeTargetSourceDto | null } = {}
): Promise<{ worktrees: WorktreeDto[] }> {
  const args: Record<string, unknown> = { session };
  if (options.expectedSource) args.expectedSource = options.expectedSource;
  return await socketClient.call('worktrees', 'list', args, { signal: options.signal, key: options.key });
}

export async function removeSessionWorktree(
  args: {
    path: string;
    force?: boolean;
    root?: string | null;
    session?: string | null;
    projectId?: string | null;
    expectedSource?: WorktreeTargetSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ message: string; worktrees: WorktreeDto[] }> {
  const payload: Record<string, unknown> = { path: args.path, force: Boolean(args.force) };
  if (args.root) payload.root = args.root;
  if (args.session) payload.session = args.session;
  if (args.projectId) payload.projectId = args.projectId;
  if (args.expectedSource) payload.expectedSource = args.expectedSource;
  return await socketClient.call('worktrees', 'remove', payload, options);
}

export async function archiveSessionWorktree(
  args: {
    path: string;
    root?: string | null;
    session?: string | null;
    projectId?: string | null;
    expectedSource?: WorktreeTargetSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ message: string; archivePath: string; worktrees: WorktreeDto[] }> {
  const payload: Record<string, unknown> = { path: args.path };
  if (args.root) payload.root = args.root;
  if (args.session) payload.session = args.session;
  if (args.projectId) payload.projectId = args.projectId;
  if (args.expectedSource) payload.expectedSource = args.expectedSource;
  return await socketClient.call('worktrees', 'archive', payload, options);
}

export async function inspectWorktreeHelper(
  args: {
    facts: string;
    session?: string | null;
    expectedSource?: WorktreeTargetSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ answer: string }> {
  const payload: Record<string, unknown> = { facts: args.facts };
  if (args.session) payload.session = args.session;
  if (args.expectedSource) payload.expectedSource = args.expectedSource;
  return await socketClient.call('worktrees', 'inspectHelper', payload, options);
}

export async function startWorktreeSession(
  args: {
    title: string;
    prompt: string;
    cwd: string;
    projectPath?: string | null;
    session?: string | null;
    projectId?: string | null;
    agent?: string | null;
    expectedSource?: WorktreeTargetSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ sessionId: string; messageId: string; agent: string }> {
  const payload: Record<string, unknown> = {
    title: args.title,
    prompt: args.prompt,
    cwd: args.cwd
  };
  if (args.projectPath) payload.projectPath = args.projectPath;
  if (args.session) payload.session = args.session;
  if (args.projectId) payload.projectId = args.projectId;
  if (args.agent) payload.agent = args.agent;
  if (args.expectedSource) payload.expectedSource = args.expectedSource;
  return await socketClient.call('worktrees', 'startAgentSession', payload, options);
}

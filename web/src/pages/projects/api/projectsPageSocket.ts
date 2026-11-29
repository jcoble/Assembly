/**
 * Page-scoped .NET WebSocket adapters for Projects: folder browsing, project creation via
 * git/start (createProject), registry mutations, atomic removeWithSessions, and native folder picking.
 */

import { projectDirectoryStore, type ProjectRecord } from '@/entities/project';
import {
  addProject,
  cancelGitOperation,
  fetchGitOperationHost,
  fetchProjectFolders,
  fetchProjectRecentParent,
  inspectLocalFolder,
  isSocketAbort,
  pickNativeFolder,
  pinProject,
  releaseGitOperation,
  removeProject,
  removeProjectWithSessions,
  renameProject,
  setProjectRoot,
  startGitOperation,
  subscribeGitOperation,
  type GitOperationStatusDto
} from '@/shared/api';
import { createAbortScope, presentError } from '@/shared/lib';
import type { ProjectFolderListing } from '../model/projectFolderBrowser';

export type ProjectCreateKind = 'empty' | 'git' | 'clone';

export interface CreateProjectRequest {
  machine: string;
  parentPath: string;
  name: string;
  kind: ProjectCreateKind;
  source: string | null;
}

export interface CreateProjectOperationHandle {
  cancel: () => void;
  dispose: () => void;
}

function isMissingFolderMessage(error: unknown): boolean {
  const message = error instanceof Error ? error.message : String(error);
  return /does not exist/i.test(message);
}

/** Lists subdirectories on `machine` (`"local"` for local) via `.NET` `projects/folders`. */
export async function listProjectFolders(
  args: { machine: string; path: string },
  signal?: AbortSignal
): Promise<ProjectFolderListing> {
  return await fetchProjectFolders(
    { machine: args.machine || 'local', path: args.path },
    { signal, key: 'projects:folders' }
  );
}

/**
 * Checks whether a candidate project path exists on `machine`, surfacing `.NET` inspection
 * refusals (bare repo, `.git`, nested inside another repository, or plain file).
 */
export async function checkProjectFolderExists(
  args: { machine: string; path: string },
  signal?: AbortSignal
): Promise<{ exists: boolean }> {
  const machine = args.machine || 'local';
  try {
    if (machine === 'local') {
      await inspectLocalFolder(args.path, { signal });
    } else {
      await fetchProjectFolders({ machine, path: args.path }, { signal, key: 'projects:check-folder' });
    }
    return { exists: true };
  } catch (error) {
    if (signal?.aborted || isSocketAbort(error)) throw error;
    if (isMissingFolderMessage(error)) return { exists: false };
    throw error;
  }
}

export async function readRecentProjectParent(
  machine: string,
  signal?: AbortSignal
): Promise<string> {
  const res = await fetchProjectRecentParent(machine || 'local', { signal });
  return res.path ?? '';
}

export async function registerExistingProject(
  machine: string,
  path: string,
  signal?: AbortSignal
): Promise<ProjectRecord> {
  const result = await addProject({ machine: machine || 'local', path }, { signal });
  await projectDirectoryStore.reload();
  return result.project;
}

export async function renameRegisteredProject(id: string, title: string, signal?: AbortSignal): Promise<void> {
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

/** Opens the host OS's native folder picker on the local desktop machine via `.NET` `projects/pickNativeFolder`. */
export async function pickNativeProjectFolder(
  initialPath: string | null = null,
  signal?: AbortSignal
): Promise<{ path: string | null }> {
  return await pickNativeFolder(initialPath, { signal });
}

function extractProjectFromOperation(status: GitOperationStatusDto): ProjectRecord | null {
  if (!status.result || typeof status.result !== 'object') return null;
  const payload = status.result as { project?: ProjectRecord };
  return payload.project ?? null;
}

function extractErrorFromOperation(status: GitOperationStatusDto): string {
  if (typeof status.error === 'string' && status.error.trim()) return status.error;
  if (status.state === 'cancelled') return 'Project creation was cancelled.';
  if (status.state === 'uncertain') {
    return 'Project creation state is uncertain. Refresh Projects to confirm whether it was added.';
  }
  return 'Could not create the project.';
}

/**
 * Starts a `.NET` `git/start` (`action: "createProject"`) operation and observes its
 * `gitOperation` topic stream until a terminal state arrives. Push-driven (zero raw Promises).
 */
export function startCreateProjectOperation(
  request: CreateProjectRequest,
  callbacks: {
    onSucceeded: (project: ProjectRecord) => void;
    onFailed: (message: string) => void;
  }
): CreateProjectOperationHandle {
  const scope = createAbortScope();
  let unsub: (() => void) | null = null;
  let activeHost: { instanceId: string; machine: string } | null = null;
  let activeOperationId: string | null = null;
  let finished = false;

  const cleanupSubscription = () => {
    unsub?.();
    unsub = null;
  };

  const releaseBestEffort = async (operationId: string, instanceId: string) => {
    try {
      await releaseGitOperation({ operationId, action: 'createProject', instanceId });
    } catch {
      // Best-effort cleanup after terminal state.
    }
  };

  const cancelBestEffort = async (operationId: string, instanceId: string) => {
    try {
      await cancelGitOperation({ operationId, action: 'createProject', instanceId });
    } catch {
      // Best-effort cancellation.
    }
  };

  const handleStatus = async (status: GitOperationStatusDto) => {
    if (finished) return;
    if (
      status.state !== 'succeeded' &&
      status.state !== 'failed' &&
      status.state !== 'cancelled' &&
      status.state !== 'uncertain'
    ) {
      return;
    }
    finished = true;
    cleanupSubscription();
    const opId = activeOperationId;
    const instanceId = activeHost?.instanceId;
    if (opId && instanceId) void releaseBestEffort(opId, instanceId);

    if (status.state === 'succeeded') {
      const project = extractProjectFromOperation(status);
      await projectDirectoryStore.reload();
      if (scope.signal.aborted) return;
      if (project) {
        callbacks.onSucceeded(project);
      } else {
        callbacks.onFailed('Project was created, but its record was missing from the response.');
      }
      return;
    }

    callbacks.onFailed(extractErrorFromOperation(status));
  };

  const run = async () => {
    const signal = scope.signal;
    try {
      const host = await fetchGitOperationHost({ action: 'createProject' }, { signal });
      if (signal.aborted || finished) return;
      activeHost = host;
      const operationId = crypto.randomUUID();
      activeOperationId = operationId;

      unsub = subscribeGitOperation(host.machine, operationId, (event) => {
        if (finished) return;
        if (event.type === 'state') {
          for (const entry of event.items) {
            if (entry.item) void handleStatus(entry.item);
          }
        } else if (event.type === 'change' && event.item) {
          void handleStatus(event.item);
        } else if (event.type === 'error') {
          finished = true;
          cleanupSubscription();
          callbacks.onFailed(event.message);
        }
      });

      const initial = await startGitOperation(
        {
          instanceId: host.instanceId,
          operationId,
          session: null,
          action: 'createProject',
          args: {
            machine: request.machine || 'local',
            parentPath: request.parentPath,
            name: request.name,
            kind: request.kind,
            source: request.source
          }
        },
        { signal }
      );
      if (signal.aborted || finished) return;
      void handleStatus(initial);
    } catch (error) {
      if (signal.aborted || finished || isSocketAbort(error)) return;
      finished = true;
      cleanupSubscription();
      callbacks.onFailed(presentError(error).summary);
    }
  };

  void run();

  return {
    cancel(): void {
      if (finished) return;
      finished = true;
      cleanupSubscription();
      scope.dispose();
      if (activeOperationId && activeHost) {
        void cancelBestEffort(activeOperationId, activeHost.instanceId);
      }
    },
    dispose(): void {
      finished = true;
      cleanupSubscription();
      scope.dispose();
    }
  };
}

/**
 * Socket adapters for the unified Project Setup flow:
 *   - `projects/inspectPath` (works on local & remote machines)
 *   - `projects/folders` (structured `entries` with graceful `directories` fallback)
 *   - `projects/add` (optional custom `title`)
 *   - `projects/recentParent` & `projects/pickNativeFolder`
 *   - `git/start` (`action: "createProject"`) via push-driven `launchGitOperation`
 */

import { projectDirectoryStore, type ProjectRecord } from '@/entities/project';
import {
  fetchProjectRecentParent,
  launchGitOperation,
  pickNativeFolder,
  socketClient,
  type GitOperationHandle,
  type GitOperationStatusDto
} from '@/shared/api';

export interface InspectedPathInfo {
  rootPath: string;
  title: string;
  repoKey: string | null;
  isGit: boolean;
  commonDir: string | null;
  unborn: boolean;
  branch?: string | null;
}

export interface InspectPathResponse {
  inspection: InspectedPathInfo;
  existingProject: ProjectRecord | null;
  isLinkedWorktree: boolean;
  mainCheckoutPath: string | null;
}

export interface SetupFolderEntryDto {
  name: string;
  path: string;
  isGit: boolean;
  alreadyAddedProjectId: string | null;
  branch?: string | null;
}

export interface SetupFolderListing {
  path: string;
  directories: string[];
  truncated: boolean;
  entries?: SetupFolderEntryDto[];
  totalMatched?: number;
}

export type SetupCreateKind = 'git' | 'empty' | 'clone';

export interface SetupCreateProjectParams {
  machine: string;
  parentPath: string;
  name: string;
  title?: string | null;
  kind: SetupCreateKind;
  source?: string | null;
}

export async function inspectProjectPath(
  args: { machine: string; path: string },
  signal?: AbortSignal,
  key = 'project-setup:inspectPath'
): Promise<InspectPathResponse> {
  return await socketClient.call<InspectPathResponse>(
    'projects',
    'inspectPath',
    { machine: args.machine || 'local', path: args.path },
    { signal, key }
  );
}

export async function listSetupFolders(
  args: {
    machine: string;
    path: string;
    filter?: string | null;
    includeHidden?: boolean;
    limit?: number;
  },
  signal?: AbortSignal
): Promise<SetupFolderListing> {
  const payload: Record<string, unknown> = {
    machine: args.machine || 'local',
    path: args.path
  };
  if (args.filter && args.filter.trim().length > 0) payload.filter = args.filter.trim();
  if (args.includeHidden !== undefined) payload.includeHidden = args.includeHidden;
  if (args.limit !== undefined) payload.limit = args.limit;
  return await socketClient.call<SetupFolderListing>('projects', 'folders', payload, {
    signal,
    key: 'project-setup:folders'
  });
}

export async function addExistingProject(
  args: { machine: string; path: string; title?: string | null },
  signal?: AbortSignal
): Promise<{ project: ProjectRecord; inspection: InspectedPathInfo; alreadyExisted: boolean }> {
  const payload: Record<string, unknown> = {
    machine: args.machine || 'local',
    path: args.path
  };
  const cleanTitle = args.title?.trim();
  if (cleanTitle) payload.title = cleanTitle;

  const result = await socketClient.call<{
    project: ProjectRecord;
    inspection: InspectedPathInfo;
    alreadyExisted: boolean;
  }>('projects', 'add', payload, { signal });
  await projectDirectoryStore.reload();
  return result;
}

export async function readRecentParent(machine: string, signal?: AbortSignal): Promise<string> {
  const res = await fetchProjectRecentParent(machine || 'local', { signal });
  return res.path ?? '';
}

export async function pickNativeOsFolder(
  initialPath: string | null = null,
  signal?: AbortSignal
): Promise<{ path: string | null }> {
  return await pickNativeFolder(initialPath, { signal });
}

function extractCreatedProject(status: GitOperationStatusDto): ProjectRecord | null {
  if (!status.result || typeof status.result !== 'object') return null;
  const candidate = status.result as { project?: ProjectRecord; id?: string; rootPath?: string };
  if (candidate.project && typeof candidate.project.id === 'string') {
    return candidate.project;
  }
  if (typeof candidate.id === 'string' && typeof candidate.rootPath === 'string') {
    return candidate as unknown as ProjectRecord;
  }
  return null;
}

function describeOperationFailure(status: GitOperationStatusDto): string {
  if (typeof status.error === 'string' && status.error.trim().length > 0) {
    return status.error.trim();
  }
  if (status.state === 'cancelled') return 'Project setup was cancelled.';
  if (status.state === 'uncertain') {
    return 'Project creation state is uncertain. Refresh Projects to confirm whether it was added.';
  }
  return 'Could not create the project.';
}

/**
 * Runs `.NET` `git/start` (`action: "createProject"`) via the shared push-driven
 * `launchGitOperation` lifecycle (zero timers, zero raw Promises).
 */
export function startCreateProject(
  params: SetupCreateProjectParams,
  callbacks: {
    onUpdate?: (status: GitOperationStatusDto) => void;
    onSucceeded: (project: ProjectRecord) => void;
    onFailed: (message: string) => void;
  }
): GitOperationHandle {
  let closed = false;

  async function finalizeSuccess(project: ProjectRecord): Promise<void> {
    await projectDirectoryStore.reload();
    if (closed) return;
    callbacks.onSucceeded(project);
  }

  const args: Record<string, unknown> = {
    machine: params.machine || 'local',
    parentPath: params.parentPath,
    name: params.name,
    kind: params.kind,
    source: params.source ?? null
  };
  const cleanTitle = params.title?.trim();
  if (cleanTitle) args.title = cleanTitle;

  const handle = launchGitOperation({
    action: 'createProject',
    session: null,
    args,
    onUpdate(status) {
      if (!closed) callbacks.onUpdate?.(status);
    },
    onComplete(status) {
      if (closed) return;
      if (status.state === 'succeeded') {
        const project = extractCreatedProject(status);
        if (project) {
          void finalizeSuccess(project);
        } else {
          callbacks.onFailed('Project was created, but its record was missing from the response.');
        }
        return;
      }
      callbacks.onFailed(describeOperationFailure(status));
    },
    onTransportError(message) {
      if (!closed) callbacks.onFailed(message);
    }
  });

  return {
    operationId: handle.operationId,
    cancel(): void {
      closed = true;
      handle.cancel();
    },
    dispose(): void {
      closed = true;
      handle.dispose();
    }
  };
}

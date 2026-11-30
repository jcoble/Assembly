/**
 * Live `.NET` WebSocket file & workspace IO for the Code Editor (`pages/code-editor/`).
 *
 * Honors checkout safety on both local and remote sessions:
 * - Resolves `files/owner` on open
 * - Streams file text via `/socket/bulk` (`files/read` + `files/release`)
 * - Saves via chunked `/socket/bulk` (`files/beginSave`, `files/saveChunk`, `files/commitSave`,
 *   `files/dropSave`), sending `expectedRevision` on `beginSave` and `expectedOwner` +
 *   `expectedSource` on every save-protocol call.
 */

import {
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForTarget
} from '@/entities/git-repository';
import {
  readWorkspaceSnapshot,
  runChunkedUpload,
  saveWorkspaceSnapshot,
  socketClient,
  type ExpectedSourceDto,
  type FileChunkDto,
  type FileEntryDto,
  type FileListingDto,
  type FileOwnershipDto,
  type FileSaveResultDto
} from '@/shared/api';
import {
  workbenchTargetKey,
  workbenchTargetSessionField,
  workbenchTargetWorkspaceKey,
  type WorkbenchTarget
} from '@/shared/routing';

export interface EditorFileReadResult {
  content: string;
  size: number;
  revision: string;
  lineCount: number;
  binary: boolean;
  owner: FileOwnershipDto;
}

export interface EditorFileIoTransport {
  resolveOwner(target: WorkbenchTarget, signal?: AbortSignal): Promise<FileOwnershipDto>;
  resolveExpectedSource(target: WorkbenchTarget, signal?: AbortSignal): Promise<ExpectedSourceDto | null>;
  readChunk(
    args: {
      session: string;
      path: string;
      offset: number;
      revision?: string;
      expectedOwner?: FileOwnershipDto;
      expectedSource?: ExpectedSourceDto;
    },
    options: { signal?: AbortSignal; key?: string }
  ): Promise<FileChunkDto>;
  releaseRead(args: {
    session: string;
    path: string;
    revision: string;
    expectedOwner?: FileOwnershipDto;
  }): Promise<void>;
  beginSave(
    args: {
      session: string;
      path: string;
      expectedRevision: string;
      size: number;
      expectedOwner?: FileOwnershipDto;
      expectedSource?: ExpectedSourceDto;
    },
    options: { signal?: AbortSignal }
  ): Promise<{ upload: string }>;
  saveChunk(
    args: {
      upload: string;
      offset: number;
      data: string;
      expectedOwner?: FileOwnershipDto;
      expectedSource?: ExpectedSourceDto;
    },
    options: { signal?: AbortSignal }
  ): Promise<void>;
  commitSave(
    args: {
      upload: string;
      expectedOwner?: FileOwnershipDto;
      expectedSource?: ExpectedSourceDto;
    },
    options: { signal?: AbortSignal }
  ): Promise<FileSaveResultDto>;
  dropSave(args: {
    upload: string;
    expectedOwner?: FileOwnershipDto;
    expectedSource?: ExpectedSourceDto;
  }): Promise<void>;
}

export const defaultEditorFileIoTransport: EditorFileIoTransport = {
  async resolveOwner(target, signal) {
    const session = workbenchTargetSessionField(target);
    const expectedSource = await resolveExpectedSourceForTarget(target, signal);
    return await socketClient.call<FileOwnershipDto>(
      'files',
      'owner',
      { session, ...(expectedSource ? { expectedSource } : {}) },
      { signal, key: `editor:owner:${workbenchTargetKey(target)}` }
    );
  },
  async resolveExpectedSource(target, signal) {
    return await resolveExpectedSourceForTarget(target, signal);
  },
  async readChunk(args, options) {
    return await socketClient.call<FileChunkDto>('files', 'read', args, {
      channel: 'bulk',
      signal: options.signal,
      key: options.key
    });
  },
  async releaseRead(args) {
    await socketClient.call('files', 'release', args, { channel: 'bulk' });
  },
  async beginSave(args, options) {
    return await socketClient.call<{ upload: string }>('files', 'beginSave', args, {
      channel: 'bulk',
      signal: options.signal
    });
  },
  async saveChunk(args, options) {
    await socketClient.call('files', 'saveChunk', args, {
      channel: 'bulk',
      signal: options.signal
    });
  },
  async commitSave(args, options) {
    return await socketClient.call<FileSaveResultDto>('files', 'commitSave', args, {
      channel: 'bulk',
      signal: options.signal
    });
  },
  async dropSave(args) {
    await socketClient.call('files', 'dropSave', args, { channel: 'bulk' });
  }
};

/** Reads a text file in chunks over `/socket/bulk`, releasing the read snapshot on exit. */
export async function readEditorFileOverSocket(
  args: {
    target: WorkbenchTarget;
    relativePath: string;
    expectedOwner?: FileOwnershipDto | null;
    signal?: AbortSignal;
  },
  transport: EditorFileIoTransport = defaultEditorFileIoTransport
): Promise<EditorFileReadResult> {
  const session = workbenchTargetSessionField(args.target);
  const key = `editor:read:${workbenchTargetKey(args.target)}:${args.relativePath}`;
  try {
    const owner = args.expectedOwner ?? (await transport.resolveOwner(args.target, args.signal));
    if (args.signal?.aborted) throw new Error('Read aborted');
    const expectedSource = await transport.resolveExpectedSource(args.target, args.signal);
    if (args.signal?.aborted) throw new Error('Read aborted');

    const guard = {
      expectedOwner: owner,
      ...(expectedSource ? { expectedSource } : {})
    };
    const first = await transport.readChunk(
      { session, path: args.relativePath, offset: 0, ...guard },
      { signal: args.signal, key }
    );
    if (first.binary || first.nextOffset === null || first.nextOffset === undefined) {
      return {
        content: first.content,
        size: first.size,
        revision: first.revision,
        lineCount: first.lineCount,
        binary: first.binary,
        owner
      };
    }

    let content = first.content;
    let nextOffset: number | null = first.nextOffset;
    let last = first;
    try {
      while (nextOffset !== null && nextOffset !== undefined) {
        if (args.signal?.aborted) throw new Error('Read aborted');
        const chunk = await transport.readChunk(
          { session, path: args.relativePath, offset: nextOffset, revision: first.revision, ...guard },
          { signal: args.signal, key }
        );
        content += chunk.content;
        nextOffset = chunk.nextOffset;
        last = chunk;
      }
    } finally {
      try {
        await transport.releaseRead({
          session,
          path: args.relativePath,
          revision: first.revision,
          expectedOwner: owner
        });
      } catch {
        // Ignore release cleanup failures.
      }
    }

    return {
      content,
      size: last.size,
      revision: first.revision,
      lineCount: last.lineCount,
      binary: false,
      owner
    };
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

/**
 * Atomically saves a file over `/socket/bulk` (`beginSave` -> `saveChunk` -> `commitSave`),
 * dropping the staged upload on error/abort and honoring `expectedRevision`, `expectedOwner`,
 * and `expectedSource` on every protocol call.
 */
export async function saveEditorFileOverSocket(
  args: {
    target: WorkbenchTarget;
    relativePath: string;
    content: string;
    expectedRevision: string;
    expectedOwner?: FileOwnershipDto | null;
    chunkBytes?: number;
    signal?: AbortSignal;
  },
  transport: EditorFileIoTransport = defaultEditorFileIoTransport
): Promise<FileSaveResultDto> {
  const session = workbenchTargetSessionField(args.target);
  try {
    const owner = args.expectedOwner ?? (await transport.resolveOwner(args.target, args.signal));
    if (args.signal?.aborted) throw new Error('Save aborted');
    const expectedSource = await transport.resolveExpectedSource(args.target, args.signal);
    if (args.signal?.aborted) throw new Error('Save aborted');

    const guard = {
      expectedOwner: owner,
      ...(expectedSource ? { expectedSource } : {})
    };

    return await runChunkedUpload<FileSaveResultDto>(
      args.content,
      {
        chunkBytes: args.chunkBytes,
        begin: async (size) => {
          const res = await transport.beginSave(
            {
              session,
              path: args.relativePath,
              expectedRevision: args.expectedRevision,
              size,
              ...guard
            },
            { signal: args.signal }
          );
          return res.upload;
        },
        sendChunk: async (upload, offset, data) => {
          await transport.saveChunk({ upload, offset, data, ...guard }, { signal: args.signal });
        },
        commit: async (upload) =>
          await transport.commitSave({ upload, ...guard }, { signal: args.signal }),
        drop: async (upload) => {
          await transport.dropSave({ upload, ...guard });
        }
      },
      { signal: args.signal }
    );
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

/** Lists one directory for the editor header breadcrumb menu via live `.NET` `files/list`. */
export async function listEditorBreadcrumbEntries(args: {
  target: WorkbenchTarget;
  dir: string;
  expectedOwner?: FileOwnershipDto | null;
  signal?: AbortSignal;
}): Promise<FileEntryDto[]> {
  const session = workbenchTargetSessionField(args.target);
  const expectedSource = await resolveExpectedSourceForTarget(args.target, args.signal);
  try {
    const listing = await socketClient.call<FileListingDto>(
      'files',
      'list',
      {
        session,
        dir: args.dir,
        includeExcluded: false,
        descending: false,
        ...(args.expectedOwner ? { expectedOwner: args.expectedOwner } : {}),
        ...(expectedSource ? { expectedSource } : {})
      },
      { signal: args.signal, key: `editor:breadcrumb:${workbenchTargetKey(args.target)}:${args.dir}` }
    );
    return listing.entries ?? [];
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

export async function loadEditorWorkspaceSnapshot(
  target: WorkbenchTarget,
  signal?: AbortSignal
): Promise<{ snapshot?: unknown; revision: number } | null> {
  const key = workbenchTargetWorkspaceKey(target);
  if (!key) return null;
  return await readWorkspaceSnapshot(key, { signal, key: `editor:workspace:${workbenchTargetKey(target)}` });
}

export async function persistEditorWorkspaceSnapshot(
  target: WorkbenchTarget,
  expectedRevision: number,
  snapshot: unknown,
  signal?: AbortSignal
): Promise<{ revision: number } | null> {
  const key = workbenchTargetWorkspaceKey(target);
  if (!key) return null;
  return await saveWorkspaceSnapshot({ ...key, expectedRevision, snapshot }, { signal });
}

export interface EditorBinaryFileReadResult {
  mimeType: string;
  size: number;
  revision: string;
  base64: string;
  owner: FileOwnershipDto;
}

/** Reads a bounded binary/image file over `/socket/bulk`, honoring `expectedOwner` and `expectedSource`. */
export async function readEditorBinaryImage(args: {
  target: WorkbenchTarget;
  relativePath: string;
  expectedOwner?: FileOwnershipDto | null;
  signal?: AbortSignal;
}): Promise<EditorBinaryFileReadResult> {
  const session = workbenchTargetSessionField(args.target);
  const key = `editor:readBinary:${workbenchTargetKey(args.target)}:${args.relativePath}`;
  try {
    const owner =
      args.expectedOwner ??
      (await defaultEditorFileIoTransport.resolveOwner(args.target, args.signal));
    if (args.signal?.aborted) throw new Error('Read aborted');
    const expectedSource = await defaultEditorFileIoTransport.resolveExpectedSource(
      args.target,
      args.signal
    );
    if (args.signal?.aborted) throw new Error('Read aborted');

    const payload = await socketClient.call<{
      mimeType: string;
      size: number;
      revision: string;
      base64: string;
    }>(
      'files',
      'readBinary',
      {
        session,
        path: args.relativePath,
        expectedOwner: owner,
        ...(expectedSource ? { expectedSource } : {})
      },
      { channel: 'bulk', signal: args.signal, key }
    );
    return { ...payload, owner };
  } catch (error) {
    invalidateExpectedSourceIfStale(error, args.target.machine);
    throw error;
  }
}

export function base64ToBlobUrl(base64: string, mimeType: string): string {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) {
    bytes[i] = binary.charCodeAt(i);
  }
  return URL.createObjectURL(new Blob([bytes], { type: mimeType }));
}

import { runChunkedUpload } from '../bulk-transfer/bulkTransfer';
import { socketClient } from '../socket/socketClient';

export interface FileOwnershipDto {
  machine: string;
  checkoutRoot: string;
  remoteSessionId?: string | null;
  file?: string | null;
}

export interface FileEntryDto {
  path: string;
  name: string;
  isDirectory: boolean;
  excluded: boolean;
}

export interface FileListingDto {
  entries: FileEntryDto[];
  truncated: boolean;
  nextCursor?: { generation: number; after: string } | null;
}

export interface FileChunkDto {
  content: string;
  size: number;
  revision: string;
  lineCount: number;
  binary: boolean;
  nextOffset: number | null;
}

export interface FileSaveResultDto {
  state: string;
  revision: string | null;
  error: { code: string; message: string } | null;
}

export async function fetchFileOwner(
  session: string,
  options: { signal?: AbortSignal } = {}
): Promise<FileOwnershipDto> {
  return await socketClient.call<FileOwnershipDto>('files', 'owner', { session }, options);
}

export async function observeFiles(
  session: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ lease: string; generation: number }> {
  return await socketClient.call('files', 'observe', { session }, options);
}

export async function unobserveFiles(lease: string): Promise<{ released: boolean }> {
  return await socketClient.call('files', 'unobserve', { lease });
}

export async function listFiles(
  args: { session: string; dir?: string; includeExcluded?: boolean; descending?: boolean; cursor?: unknown },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<FileListingDto> {
  return await socketClient.call<FileListingDto>('files', 'list', { dir: '', ...args }, options);
}

export async function searchFiles(
  args: { session: string; query: string; mode?: 'name' | 'content'; includeExcluded?: boolean; searchId?: string; pageSize?: number },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<Record<string, unknown>> {
  return await socketClient.call('files', 'search', { ...args }, options);
}

export async function releaseFileSearch(searchId: string): Promise<void> {
  await socketClient.call('files', 'releaseSearch', { searchId });
}

export async function readFileContent(
  args: { session: string; path: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<FileChunkDto> {
  const first = await socketClient.call<FileChunkDto>(
    'files',
    'read',
    { session: args.session, path: args.path, offset: 0 },
    { channel: 'bulk', signal: options.signal, key: options.key }
  );
  if (first.binary || first.nextOffset === null || first.nextOffset === undefined) {
    return first;
  }
  let content = first.content;
  let nextOffset: number | null = first.nextOffset;
  let last = first;
  try {
    while (nextOffset !== null && nextOffset !== undefined) {
      const chunk: FileChunkDto = await socketClient.call<FileChunkDto>(
        'files',
        'read',
        { session: args.session, path: args.path, offset: nextOffset, revision: first.revision },
        { channel: 'bulk', signal: options.signal, key: options.key }
      );
      content += chunk.content;
      nextOffset = chunk.nextOffset;
      last = chunk;
    }
  } finally {
    try {
      await socketClient.call(
        'files',
        'release',
        { session: args.session, path: args.path, revision: first.revision },
        { channel: 'bulk' }
      );
    } catch {
      // Ignore release cleanup failures.
    }
  }
  return { ...last, content, nextOffset: null };
}

export async function saveFileContent(
  args: {
    session: string;
    path: string;
    content: string;
    expectedRevision: string;
    expectedOwner?: FileOwnershipDto;
    expectedSource?: Record<string, unknown>;
  },
  options: { signal?: AbortSignal } = {}
): Promise<FileSaveResultDto> {
  const guard = {
    ...(args.expectedOwner ? { expectedOwner: args.expectedOwner } : {}),
    ...(args.expectedSource ? { expectedSource: args.expectedSource } : {})
  };
  return await runChunkedUpload<FileSaveResultDto>(
    args.content,
    {
      begin: async (size) => {
        const res = await socketClient.call<{ upload: string }>(
          'files',
          'beginSave',
          { session: args.session, path: args.path, expectedRevision: args.expectedRevision, size, ...guard },
          { channel: 'bulk', signal: options.signal }
        );
        return res.upload;
      },
      sendChunk: async (upload, offset, data) => {
        await socketClient.call('files', 'saveChunk', { upload, offset, data, ...guard }, { channel: 'bulk', signal: options.signal });
      },
      commit: async (upload) =>
        await socketClient.call<FileSaveResultDto>('files', 'commitSave', { upload, ...guard }, { channel: 'bulk', signal: options.signal }),
      drop: async (upload) => {
        await socketClient.call('files', 'dropSave', { upload, ...guard }, { channel: 'bulk' });
      }
    },
    options
  );
}

export async function runFileAction(
  args: { session: string; kind: 'createFile' | 'createFolder' | 'trash' | 'rename' | 'move' | 'copy'; path: string; destination?: string; revision?: string },
  options: { signal?: AbortSignal } = {}
): Promise<{ state: string; path?: string | null; error?: unknown }> {
  return await socketClient.call('files', 'action', { ...args }, options);
}

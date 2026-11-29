/**
 * Typed `.NET` WebSocket wrappers for `Assembly.Infrastructure/Notion/NotionCalls.cs`.
 *
 * Channel routing matches `NotionCalls.Register`:
 * - `/socket` (main): list, view, saveView, refresh, settings, saveSettings, clearSettings,
 *   oauthBegin, oauthClaim, oauthCancel, property, block, appendText + topics `notion-tasks`
 *   and `notion-settings`.
 * - `/socket/bulk` (`channel: 'bulk'`): export, detail, imageBegin, imageChunk, imageCommit,
 *   imageDrop.
 *
 * NOTE: `NotionJson.cs` sets `UnmappedMemberHandling = Disallow`, so request payloads send ONLY
 * exact camelCase fields declared on the C# records.
 */

import { bytesToBase64, runChunkedUpload } from '../bulk-transfer/bulkTransfer';
import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export const NOTION_IMAGE_DEFAULT_CHUNK_BYTES = 64 * 1024;

export interface NotionTaskRefDto {
  dataSourceId: string;
  pageId: string;
}

export interface NotionSourceDto {
  provider: string;
  dataSourceId: string;
  pageId: string;
}

export interface NotionTaskSnapshotDto {
  key: string;
  title: string;
  body: string;
  url: string;
}

export interface NotionTaskExportDto {
  source: NotionSourceDto;
  revision: string;
  task: NotionTaskSnapshotDto;
}

export interface NotionWireBlockDto {
  id: string;
  kind: string;
  content: Record<string, unknown>;
  children: NotionWireBlockDto[];
}

export interface NotionDetailArgsDto {
  source: NotionTaskRefDto;
  after?: string | null;
}

export interface NotionDetailPageDto {
  operationId: string;
  revision: string;
  properties: Record<string, unknown> | null;
  blocks: NotionWireBlockDto[];
  comments: Record<string, unknown>[];
  next: string | null;
  bodyComplete: boolean;
  commentsUnavailable: boolean;
}

export interface NotionImageBeginDto {
  source: NotionTaskRefDto;
  mime: string;
  size: number;
}

export interface NotionImageChunkDto {
  uploadId: string;
  offset: number;
  data: string;
}

export interface NotionImageLeaseDto {
  uploadId: string;
  chunkBytes: number;
}

export interface NotionEditReceiptDto {
  pageId: string;
  revision: string;
  state: string;
  error: string | null;
}

export type NotionWireEditableProperty = 'title' | 'Status' | 'Priority';

export interface NotionPropertyArgsDto {
  source: NotionTaskRefDto;
  property: NotionWireEditableProperty;
  value: string;
  observedRevision: string;
}

export type NotionWireEditableBlockKind =
  | 'paragraph'
  | 'heading1'
  | 'heading2'
  | 'heading3'
  | 'bullet'
  | 'numbered'
  | 'todo'
  | 'quote'
  | 'code';

export interface NotionBlockArgsDto {
  source: NotionTaskRefDto;
  blockId: string;
  kind: NotionWireEditableBlockKind;
  text: string;
  checked: boolean | null;
  observedRevision: string;
}

export interface NotionAppendArgsDto {
  source: NotionTaskRefDto;
  markdown: string;
}

export interface NotionQueryDto {
  offset?: number;
  limit?: number;
  search?: string | null;
  projectId?: string | null;
  statuses?: string[] | null;
  priorities?: string[] | null;
  sort?: 'number' | 'title';
  direction?: 'asc' | 'desc';
}

export interface NotionTaskRowDto {
  sourceId: string;
  pageId: string;
  title: string;
  keyNumber: number;
  taskKey: string;
  projectId: string;
  projectTitle: string;
  status: string;
  priority: string;
  assignee: string;
  due: string | null;
  url: string;
  fetchedMs: number;
}

export interface NotionProjectOptionDto {
  id: string;
  title: string;
}

export interface NotionTaskPageDto {
  rows: NotionTaskRowDto[];
  hasMore: boolean;
  statuses: string[];
  priorities: string[];
  projects: NotionProjectOptionDto[];
  fetchedMs: number;
  truncated: boolean;
  generation: number;
  revision: number;
}

export interface NotionRefreshReceiptDto {
  count: number;
  fetchedMs: number;
  truncated: boolean;
  generation: number;
}

export interface NotionSettingsViewDto {
  dataSourceId: string;
  hasToken: boolean;
  generation: number;
  state: string;
  error: string | null;
}

export interface NotionOAuthStartDto {
  operationId: string;
  authorizationUrl: string;
  state: string;
}

export interface NotionSaveSettingsDto {
  dataSourceId: string | null;
  token: string | null;
}

export interface NotionClaimDto {
  operationId: string;
  state: string;
  claimCode: string;
}

export interface NotionRevisionDto {
  generation: number;
  revision: number;
}

function normalizeNotionQuery(query: NotionQueryDto): Record<string, unknown> {
  const offset = Math.max(0, Math.floor(query.offset ?? 0));
  const limit = Math.max(1, Math.min(100, Math.floor(query.limit ?? 25)));
  const search = query.search && query.search.length > 0 ? query.search : null;
  const projectId = query.projectId && query.projectId.length > 0 ? query.projectId : null;
  const statuses = query.statuses && query.statuses.length > 0 ? [...query.statuses] : null;
  const priorities = query.priorities && query.priorities.length > 0 ? [...query.priorities] : null;
  const sort = query.sort === 'title' ? 'title' : 'number';
  const direction = query.direction === 'asc' ? 'asc' : 'desc';
  return { offset, limit, search, projectId, statuses, priorities, sort, direction };
}

function normalizeTaskRef(source: NotionTaskRefDto): NotionTaskRefDto {
  return { dataSourceId: source.dataSourceId, pageId: source.pageId };
}

/** Subscribes to `.NET` `notion-tasks` cache revision updates on `/socket`. */
export function subscribeNotionTasks(
  listener: (event: TopicEvent<NotionRevisionDto>) => void
): () => void {
  return socketClient.subscribe<NotionRevisionDto>('notion-tasks', listener);
}

/** Subscribes to `.NET` `notion-settings` connection updates on `/socket`. */
export function subscribeNotionSettings(
  listener: (event: TopicEvent<NotionSettingsViewDto>) => void
): () => void {
  return socketClient.subscribe<NotionSettingsViewDto>('notion-settings', listener);
}

export async function fetchNotionTasksList(
  query: NotionQueryDto,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionTaskPageDto> {
  return await socketClient.call<NotionTaskPageDto>(
    'notion',
    'list',
    normalizeNotionQuery(query),
    options
  );
}

export async function fetchNotionTasksView(
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionQueryDto> {
  return await socketClient.call<NotionQueryDto>('notion', 'view', {}, options);
}

export async function saveNotionTasksView(
  query: NotionQueryDto,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionQueryDto> {
  return await socketClient.call<NotionQueryDto>(
    'notion',
    'saveView',
    normalizeNotionQuery(query),
    options
  );
}

export async function refreshNotionTasks(
  expectedGeneration: number,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionRefreshReceiptDto> {
  return await socketClient.call<NotionRefreshReceiptDto>(
    'notion',
    'refresh',
    { expectedGeneration },
    options
  );
}

export async function fetchNotionSettings(
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionSettingsViewDto> {
  return await socketClient.call<NotionSettingsViewDto>('notion', 'settings', {}, options);
}

export async function saveNotionSettings(
  args: NotionSaveSettingsDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionSettingsViewDto> {
  const dataSourceId = args.dataSourceId?.trim() || null;
  const token = args.token?.trim() || null;
  return await socketClient.call<NotionSettingsViewDto>(
    'notion',
    'saveSettings',
    { dataSourceId, token },
    options
  );
}

export async function clearNotionSettings(
  options: { signal?: AbortSignal } = {}
): Promise<NotionSettingsViewDto> {
  return await socketClient.call<NotionSettingsViewDto>('notion', 'clearSettings', {}, options);
}

export async function beginNotionOAuth(
  options: { signal?: AbortSignal } = {}
): Promise<NotionOAuthStartDto> {
  return await socketClient.call<NotionOAuthStartDto>('notion', 'oauthBegin', {}, options);
}

export async function claimNotionOAuth(
  args: NotionClaimDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionSettingsViewDto> {
  return await socketClient.call<NotionSettingsViewDto>(
    'notion',
    'oauthClaim',
    { operationId: args.operationId, state: args.state, claimCode: args.claimCode },
    options
  );
}

export async function cancelNotionOAuth(
  operationId: string,
  options: { signal?: AbortSignal } = {}
): Promise<Record<string, never>> {
  return await socketClient.call<Record<string, never>>(
    'notion',
    'oauthCancel',
    { operationId },
    options
  );
}

export async function updateNotionTaskPropertyWire(
  args: NotionPropertyArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionEditReceiptDto> {
  return await socketClient.call<NotionEditReceiptDto>(
    'notion',
    'property',
    {
      source: normalizeTaskRef(args.source),
      property: args.property,
      value: args.value,
      observedRevision: args.observedRevision
    },
    options
  );
}

export async function updateNotionTaskBlockWire(
  args: NotionBlockArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionEditReceiptDto> {
  return await socketClient.call<NotionEditReceiptDto>(
    'notion',
    'block',
    {
      source: normalizeTaskRef(args.source),
      blockId: args.blockId,
      kind: args.kind,
      text: args.text,
      checked: args.checked,
      observedRevision: args.observedRevision
    },
    options
  );
}

export async function appendNotionTaskTextWire(
  args: NotionAppendArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionEditReceiptDto> {
  return await socketClient.call<NotionEditReceiptDto>(
    'notion',
    'appendText',
    {
      source: normalizeTaskRef(args.source),
      markdown: args.markdown
    },
    options
  );
}

export async function exportNotionTask(
  source: NotionTaskRefDto,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionTaskExportDto> {
  return await socketClient.call<NotionTaskExportDto>(
    'notion',
    'export',
    { dataSourceId: source.dataSourceId, pageId: source.pageId },
    { ...options, channel: 'bulk' }
  );
}

export async function fetchNotionTaskDetailPage(
  args: NotionDetailArgsDto,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<NotionDetailPageDto> {
  const wireArgs: Record<string, unknown> = { source: normalizeTaskRef(args.source) };
  if (args.after !== undefined && args.after !== null) {
    wireArgs.after = args.after;
  }
  return await socketClient.call<NotionDetailPageDto>('notion', 'detail', wireArgs, {
    ...options,
    channel: 'bulk'
  });
}

export async function beginNotionImageUpload(
  args: NotionImageBeginDto,
  options: { signal?: AbortSignal } = {}
): Promise<NotionImageLeaseDto> {
  return await socketClient.call<NotionImageLeaseDto>(
    'notion',
    'imageBegin',
    { source: normalizeTaskRef(args.source), mime: args.mime, size: args.size },
    { ...options, channel: 'bulk' }
  );
}

export async function sendNotionImageChunk(
  args: NotionImageChunkDto,
  options: { signal?: AbortSignal } = {}
): Promise<Record<string, never>> {
  return await socketClient.call<Record<string, never>>(
    'notion',
    'imageChunk',
    { uploadId: args.uploadId, offset: args.offset, data: args.data },
    { ...options, channel: 'bulk' }
  );
}

export async function commitNotionImageUpload(
  uploadId: string,
  options: { signal?: AbortSignal } = {}
): Promise<NotionEditReceiptDto> {
  return await socketClient.call<NotionEditReceiptDto>(
    'notion',
    'imageCommit',
    { uploadId },
    { ...options, channel: 'bulk' }
  );
}

export async function dropNotionImageUpload(
  uploadId: string,
  options: { signal?: AbortSignal } = {}
): Promise<Record<string, never>> {
  return await socketClient.call<Record<string, never>>(
    'notion',
    'imageDrop',
    { uploadId },
    { ...options, channel: 'bulk' }
  );
}

export interface NotionImageUploadTransport {
  begin: (args: NotionImageBeginDto, options?: { signal?: AbortSignal }) => Promise<NotionImageLeaseDto>;
  chunk: (args: NotionImageChunkDto, options?: { signal?: AbortSignal }) => Promise<unknown>;
  commit: (uploadId: string, options?: { signal?: AbortSignal }) => Promise<NotionEditReceiptDto>;
  drop: (uploadId: string) => Promise<unknown>;
}

const defaultImageUploadTransport: NotionImageUploadTransport = {
  begin: beginNotionImageUpload,
  chunk: sendNotionImageChunk,
  commit: commitNotionImageUpload,
  drop: (uploadId) => dropNotionImageUpload(uploadId)
};

/**
 * Streams an image to `.NET` over `/socket/bulk` using `runChunkedUpload` + `bytesToBase64`,
 * honoring the server's leased `chunkBytes` (64 KiB) and dropping the upload on abort/error.
 */
export async function uploadNotionTaskImage(
  source: NotionTaskRefDto,
  mime: string,
  bytes: Uint8Array,
  options: { signal?: AbortSignal; transport?: NotionImageUploadTransport } = {}
): Promise<NotionEditReceiptDto> {
  const signal = options.signal;
  if (signal?.aborted) {
    throw new DOMException('Image upload aborted', 'AbortError');
  }
  const tx = options.transport ?? defaultImageUploadTransport;
  const lease = await tx.begin({ source: normalizeTaskRef(source), mime, size: bytes.byteLength }, { signal });
  if (signal?.aborted) {
    try {
      await tx.drop(lease.uploadId);
    } catch {
      // Ignore cleanup drop failures after cancellation.
    }
    throw new DOMException('Image upload aborted', 'AbortError');
  }
  const chunkBytes = lease.chunkBytes > 0 ? lease.chunkBytes : NOTION_IMAGE_DEFAULT_CHUNK_BYTES;
  // Explicit reference keeps bytesToBase64 available for callers sharing this chunk codec.
  void bytesToBase64;
  return await runChunkedUpload<NotionEditReceiptDto>(
    bytes,
    {
      chunkBytes,
      begin: async () => lease.uploadId,
      sendChunk: async (uploadId, offset, data) => {
        await tx.chunk({ uploadId, offset, data }, { signal });
      },
      commit: async (uploadId) => await tx.commit(uploadId, { signal }),
      drop: async (uploadId) => {
        await tx.drop(uploadId);
      }
    },
    { signal }
  );
}

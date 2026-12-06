/**
 * `.NET` WebSocket endpoints powering Session History (`sessions/rail`, `sessions/page`,
 * `sessions/importProviderConversation`, `sessions/delete`, `native/openPath`,
 * `native/revealInFinder`, `engine/entity`, `engine/entities`, `git/checkouts`, `sessionRail` topic).
 */

import {
  fetchGitCheckouts,
  fetchSessionsPage,
  revealPathInHost,
  socketClient,
  socketConnectionStore,
  type TopicEvent,
  type WireSessionDto
} from '@/shared/api';

export interface HistoryRailEntryDto {
  sessionId: string;
  kind: string;
  section: string;
  agent: string;
  repoUrl: string;
  group: string;
  count: number;
  machines: string[];
  title?: string | null;
  machine?: string | null;
  updatedAt: number;
  completedAt?: number | null;
  running: boolean;
  failed: boolean;
  unread: boolean;
  branch?: string | null;
  icon: string;
  preview?: string | null;
  parentSessionId?: string | null;
  depth: number;
  model?: string | null;
  worktree?: string | null;
  lastError?: string | null;
  resumeCommand?: string | null;
  lastSeenMs?: number | null;
  subagentCount?: number | null;
  subagentDone?: number | null;
}

export interface HistoryRailCursorDto {
  section: number;
  group: string;
  repoUrl: string;
  header: number;
  ordering: string;
}

export interface HistoryRailPageDto {
  totals: { needs: number };
  agents: string[];
  sessions: HistoryRailEntryDto[];
  next?: HistoryRailCursorDto | null;
  start?: number;
}

export interface HistorySessionItemDto extends WireSessionDto {
  acpSessionId?: string | null;
  repoUrl?: string | null;
  completedAt?: number | null;
  settledAt?: number | null;
  isBare?: boolean;
}

export interface HistoryEngineSessionDto {
  entityKind?: string;
  id: string;
  machine?: string;
  provider?: string | null;
  model?: string | null;
  folder?: string | null;
  title?: string | null;
  state?: string | null;
  activityState?: string | null;
  branch?: string | null;
  projectId?: string | null;
  parentId?: string | null;
  createdMs?: number | null;
  updatedMs?: number | null;
}

export interface HistoryEngineEntitiesPageDto {
  items: HistoryEngineSessionDto[];
  next?: string | null;
}

export interface HistoryRepositoryCheckoutDto {
  path: string;
  branch?: string | null;
}

export interface ProviderConversationImportRequest {
  provider: string;
  nativeSessionId: string;
  transcriptPath: string;
  cwd: string;
  title: string | null;
  machine: string;
}

export interface ProviderConversationDto {
  nativeSessionId: string;
  provider: string;
  icon?: string | null;
  machine?: string | null;
  transcriptPath: string;
  cwd: string;
  title: string;
  model?: string | null;
  branchHint?: string | null;
  updatedAtMs: number;
  messageCount?: number | null;
  latestTurnPreview?: string | null;
  resumeCommand?: string | null;
  ownedSessionId?: string | null;
}

export interface ListProviderConversationsResult {
  sessions: ProviderConversationDto[];
  truncated?: boolean;
}

export function subscribeSessionHistoryRail(
  listener: (event: TopicEvent<{ sessionId: string }>) => void
): () => void {
  return socketClient.subscribe<{ sessionId: string }>('sessionRail', listener);
}

export async function fetchSessionHistoryRail(
  args: {
    filter?: string | null;
    limit?: number;
    after?: HistoryRailCursorDto | null;
    statuses?: ('working' | 'done' | 'settled')[];
  } = {},
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<HistoryRailPageDto> {
  return await socketClient.call<HistoryRailPageDto>(
    'sessions',
    'rail',
    {
      providers: [],
      locations: [],
      statuses: args.statuses ?? ['working', 'done', 'settled'],
      groupBy: { status: false, project: false },
      sort: 'recent',
      dir: 'desc',
      folded: ['+done'],
      filter: args.filter?.trim() ? args.filter.trim() : null,
      after: args.after ?? null,
      limit: args.limit ?? 200,
      anchor: null,
      above: 0
    },
    options
  );
}

export async function fetchSessionHistoryPage(
  args: { before?: number; limit?: number; beforeId?: string; group?: 'open' | 'settled' } = {},
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{
  sessions: HistorySessionItemDto[];
  nextBefore?: number | null;
  nextBeforeId?: string | null;
}> {
  const page = await fetchSessionsPage(args, options);
  return {
    sessions: (page.sessions ?? []) as HistorySessionItemDto[],
    nextBefore: page.nextBefore ?? null,
    nextBeforeId: page.nextBeforeId ?? null
  };
}

export async function fetchSessionHistoryEntity(
  sessionId: string,
  machine: string | null,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<HistoryEngineSessionDto | null> {
  const args: Record<string, unknown> = { entityKind: 'session', entityId: sessionId };
  if (machine && machine !== 'local') args.machine = machine;
  return await socketClient.call<HistoryEngineSessionDto | null>('engine', 'entity', args, {
    channel: 'bulk',
    signal: options.signal,
    key: options.key
  });
}

export async function fetchSessionHistoryEntities(
  sessionIds: readonly string[],
  options: { after?: string | null; machine?: string | null; signal?: AbortSignal; key?: string } = {}
): Promise<HistoryEngineEntitiesPageDto> {
  const refs = sessionIds.slice(0, 200).map((id) => ({ kind: 'session', id }));
  if (refs.length === 0) return { items: [], next: null };
  const args: Record<string, unknown> = { refs };
  if (options.after) args.after = options.after;
  if (options.machine && options.machine !== 'local') args.machine = options.machine;
  return await socketClient.call<HistoryEngineEntitiesPageDto>('engine', 'entities', args, {
    channel: 'bulk',
    signal: options.signal,
    key: options.key
  });
}

export async function fetchSessionHistoryCheckouts(
  sessionId: string,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<HistoryRepositoryCheckoutDto[]> {
  const response = await fetchGitCheckouts(sessionId, options);
  return response.worktrees ?? [];
}

export { revealPathInHost };

export interface ProviderConversationImportResultDto {
  sessionId: string;
  importedRows: number;
  alreadyExisted: boolean;
  title?: string | null;
  machine?: string | null;
}

export interface DeleteSessionResultDto {
  ok: boolean;
  deleted: boolean;
  deletedIds: string[];
}

export interface OpenPathResultDto {
  opened: boolean;
  path: string;
}

function resolveRemoteMachine(machine: string | null | undefined): string | undefined {
  const local = socketConnectionStore.localEngineMachine;
  if (!machine || machine === 'local' || machine === local) return undefined;
  return machine;
}

/** Scans local and connected remote machines for unimported external provider CLI sessions. */
export async function fetchProviderConversations(
  args: { limit?: number; machine?: string | null } = {},
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<ListProviderConversationsResult> {
  const payload: Record<string, unknown> = {};
  if (args.limit !== undefined) payload.limit = args.limit;
  if (args.machine?.trim()) payload.machine = args.machine.trim();
  return await socketClient.call<ListProviderConversationsResult>(
    'sessions',
    'listProviderConversations',
    payload,
    options
  );
}

/** Imports an external provider CLI transcript into Assembly via `.NET` `sessions/importProviderConversation`. */
export async function importProviderConversation(
  request: ProviderConversationImportRequest,
  options: { signal?: AbortSignal } = {}
): Promise<ProviderConversationImportResultDto> {
  const remoteMachine = resolveRemoteMachine(request.machine);
  const payload: Record<string, unknown> = {
    provider: request.provider,
    nativeSessionId: request.nativeSessionId,
    transcriptPath: request.transcriptPath,
    cwd: request.cwd
  };
  if (request.title) payload.title = request.title;
  if (remoteMachine) payload.machine = remoteMachine;
  return await socketClient.call<ProviderConversationImportResultDto>(
    'sessions',
    'importProviderConversation',
    payload,
    options
  );
}

/** Deletes an owned session record via Backend 1A's `.NET` `sessions/delete` RPC. */
export async function deleteSessionHistoryRecord(
  sessionId: string,
  options: { signal?: AbortSignal } = {}
): Promise<DeleteSessionResultDto> {
  return await socketClient.call<DeleteSessionResultDto>(
    'sessions',
    'delete',
    { session: sessionId },
    options
  );
}

/** Opens a local file or folder via the host OS handler (`.NET` `native/openPath`). */
export async function openPathInHost(
  path: string,
  options: { machine?: string | null; signal?: AbortSignal } = {}
): Promise<OpenPathResultDto> {
  const remoteMachine = resolveRemoteMachine(options.machine);
  const payload: Record<string, unknown> = { path };
  if (remoteMachine) payload.machine = remoteMachine;
  return await socketClient.call<OpenPathResultDto>('native', 'openPath', payload, {
    signal: options.signal
  });
}

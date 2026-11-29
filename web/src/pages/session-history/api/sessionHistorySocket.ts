/**
 * `.NET` WebSocket endpoints powering Session History (`sessions/rail`, `sessions/page`,
 * `engine/entity`, `engine/entities`, `git/checkouts`, `sessionRail` topic), plus typed
 * `backendGap()` boundaries for provider conversation import, session deletion, and host path open.
 */

import {
  backendGap,
  fetchGitCheckouts,
  fetchSessionsPage,
  revealPathInHost,
  socketClient,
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

/** Importing an external provider CLI transcript into Assembly is not wired in `.NET` yet. */
export async function importProviderConversation(
  _request: ProviderConversationImportRequest
): Promise<never> {
  return backendGap(
    'sessions',
    'importProviderConversation',
    'mac-command-bar/src/lib/shell/history/components/HistoryPanel.svelte'
  );
}

/** Deleting an owned session record from History is not wired in `.NET` yet. */
export async function deleteSessionHistoryRecord(_sessionId: string): Promise<never> {
  return backendGap(
    'sessions',
    'delete',
    'mac-command-bar/src/lib/shell/history/sessionHistoryHost.ts'
  );
}

/** Opening a local file or folder via the native OS handler is not wired via hybrid IPC yet. */
export async function openPathInHost(_path: string): Promise<never> {
  return backendGap(
    'native',
    'openPath',
    'mac-command-bar/src/lib/shell/history/components/HistoryPanel.svelte'
  );
}

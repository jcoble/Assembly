import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface WireSessionDto {
  id?: string;
  sessionId?: string;
  title?: string | null;
  root?: string | null;
  checkoutRoot?: string | null;
  project?: string | null;
  projectId?: string | null;
  machine?: string | null;
  provider?: string | null;
  agent?: string | null;
  status?: string | null;
  state?: string | null;
  updatedAt?: string | number | null;
  branch?: string | null;
  parentSessionId?: string | null;
  unread?: boolean;
  needsAttention?: boolean;
}

export interface SessionsPageDto {
  sessions: WireSessionDto[];
  nextBefore?: number | null;
  nextBeforeId?: string | null;
}

/** Subscribes to the .NET `sessions` topic (newest 200 open sessions). */
export function subscribeSessions(
  listener: (event: TopicEvent<WireSessionDto | null>) => void
): () => void {
  return socketClient.subscribe<WireSessionDto | null>('sessions', listener);
}

/** Reads paginated sessions via .NET `sessions/page`. */
export async function fetchSessionsPage(
  args: { before?: number; limit?: number; beforeId?: string; group?: 'open' | 'settled' } = {},
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<SessionsPageDto> {
  return await socketClient.call<SessionsPageDto>('sessions', 'page', { ...args }, options);
}

/** Marks a session read up to seq via .NET `sessions/read`. */
export async function markSessionRead(
  args: { session: string; seq: number },
  options: { signal?: AbortSignal } = {}
): Promise<{ ok?: boolean }> {
  return await socketClient.call<{ ok?: boolean }>('sessions', 'read', args, options);
}

/** Resolves current online route identity via .NET `sessions/resolve_source`. */
export async function resolveSessionSource(
  routeMachine: string | null,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ machine: string; generation: number; routeMachine: string | null }> {
  return await socketClient.call<{ machine: string; generation: number; routeMachine: string | null }>(
    'sessions',
    'resolve_source',
    { routeMachine },
    options
  );
}

/** Resolves open target metadata via .NET `sessions/open_target`. */
export async function fetchSessionOpenTarget(
  args: Record<string, unknown>,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<Record<string, unknown>> {
  return await socketClient.call<Record<string, unknown>>('sessions', 'open_target', args, options);
}

/** Creates a new agent session via .NET `sessions/create`. */
export async function createSession(
  args: Record<string, unknown>,
  options: { signal?: AbortSignal } = {}
): Promise<Record<string, unknown>> {
  return await socketClient.call<Record<string, unknown>>('sessions', 'create', args, options);
}

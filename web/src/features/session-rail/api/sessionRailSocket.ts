import { socketClient, type TopicEvent } from '@/shared/api';
import type { RailArgs, RailChange, RailPage, SessionMarkState } from '../model/sessionRailView';

export interface SessionRenameResult {
  ok: boolean;
  title: string;
}

export interface SessionPinnedResult {
  ok: boolean;
  pinnedAt: number | null;
}

export interface SessionMoveProjectResult {
  ok: boolean;
  projectId: string | null;
}

export interface SessionOrchestratorResult {
  ok: boolean;
  orchestratorAt: number | null;
}

export interface SessionDeleteResult {
  ok: boolean;
  deleted: boolean;
  deletedIds: string[];
}

export interface SessionResumeCommandResult {
  command: string | null;
  nativeSessionId: string | null;
  folder: string | null;
  agent: string | null;
}

export async function fetchSessionRailPage(
  args: RailArgs,
  options: { signal?: AbortSignal } = {}
): Promise<RailPage> {
  return await socketClient.call<RailPage>('sessions', 'rail', { ...args }, {
    key: 'sessions/rail',
    signal: options.signal
  });
}

export async function markSessionState(
  sessionId: string,
  state: SessionMarkState,
  options: { signal?: AbortSignal } = {}
): Promise<{ ok?: boolean }> {
  return await socketClient.call<{ ok?: boolean }>(
    'sessions',
    'mark',
    { session: sessionId, state },
    { signal: options.signal }
  );
}

export function subscribeSessionRailInvalidations(
  listener: (event: TopicEvent<RailChange>) => void
): () => void {
  return socketClient.subscribe<RailChange>('sessionRail', listener);
}

export async function renameSession(
  sessionId: string,
  title: string,
  options: { signal?: AbortSignal } = {}
): Promise<SessionRenameResult> {
  return await socketClient.call<SessionRenameResult>(
    'sessions',
    'rename',
    { session: sessionId, title },
    { signal: options.signal }
  );
}

export async function setSessionPinned(
  sessionId: string,
  pinned: boolean,
  options: { signal?: AbortSignal } = {}
): Promise<SessionPinnedResult> {
  return await socketClient.call<SessionPinnedResult>(
    'sessions',
    'setPinned',
    { session: sessionId, pinned },
    { signal: options.signal }
  );
}

export async function moveSessionToProject(
  sessionId: string,
  projectId: string | null,
  options: { signal?: AbortSignal } = {}
): Promise<SessionMoveProjectResult> {
  return await socketClient.call<SessionMoveProjectResult>(
    'sessions',
    'moveToProject',
    { session: sessionId, projectId },
    { signal: options.signal }
  );
}

export async function setMainOrchestrator(
  sessionId: string,
  enabled: boolean,
  options: { signal?: AbortSignal } = {}
): Promise<SessionOrchestratorResult> {
  return await socketClient.call<SessionOrchestratorResult>(
    'sessions',
    'setMainOrchestrator',
    { session: sessionId, enabled },
    { signal: options.signal }
  );
}

export async function deleteSession(
  sessionId: string,
  options: { signal?: AbortSignal } = {}
): Promise<SessionDeleteResult> {
  return await socketClient.call<SessionDeleteResult>(
    'sessions',
    'delete',
    { session: sessionId },
    { signal: options.signal }
  );
}

export async function fetchResumeCommand(
  sessionId: string,
  options: { signal?: AbortSignal } = {}
): Promise<SessionResumeCommandResult> {
  return await socketClient.call<SessionResumeCommandResult>(
    'sessions',
    'resumeCommand',
    { session: sessionId },
    { signal: options.signal }
  );
}

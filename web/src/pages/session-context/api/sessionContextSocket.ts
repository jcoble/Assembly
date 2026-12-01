/**
 * `.NET` WebSocket reads for the Session Context panel (`engine/entity`, `engine/usage`,
 * `sessionContext/touchedFiles`, `sessionContext/attachments`).
 * Never touches forbidden Chat RPCs (`rows/*`, `attachments/*`, `config/*`, `drafts/*`).
 */

import {
  fetchEngineUsage,
  socketClient,
  socketConnectionStore,
  type EngineUsageTotalsDto
} from '@/shared/api';
import type { SessionContextAttachment, SessionFileTouch } from '../model/sessionContextModel';

interface SessionTouchedFilesResponseDto {
  files?: Array<{
    path: string;
    count: number;
    lastTouchedMs: number;
    added?: number;
    removed?: number;
  }>;
}

interface SessionContextAttachmentsResponseDto {
  attachments?: Array<{
    id: string;
    name: string;
    mimeType: string;
    path?: string | null;
    previewDataUrl?: string | null;
    byteLength?: number | null;
  }>;
  truncated?: boolean;
}

function resolveRemoteMachine(machine: string | null | undefined): string | undefined {
  const local = socketConnectionStore.localEngineMachine;
  if (!machine || machine === 'local' || machine === local) return undefined;
  return machine;
}

export interface SessionContextEntityDto {
  id?: string;
  provider?: string | null;
  model?: string | null;
  effort?: string | null;
  approvalPolicy?: string | null;
  folder?: string | null;
  title?: string | null;
  state?: string | null;
  activityState?: string | null;
  branch?: string | null;
}

export async function fetchSessionContextEntity(
  sessionId: string,
  machine: string | null,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<SessionContextEntityDto | null> {
  const args: Record<string, unknown> = {
    entityKind: 'session',
    entityId: sessionId
  };
  if (machine) args.machine = machine;
  return await socketClient.call<SessionContextEntityDto | null>('engine', 'entity', args, {
    channel: 'bulk',
    signal: options.signal,
    key: options.key
  });
}

export async function fetchSessionContextUsage(
  sessionId: string,
  machine: string | null,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<EngineUsageTotalsDto> {
  return await fetchEngineUsage(
    {
      entityKind: 'session',
      entityId: sessionId,
      ...(machine ? { machine } : {})
    },
    options
  );
}

/**
 * Non-chat summary of files touched by a session's tool calls (`.NET` `sessionContext/touchedFiles`).
 */
export async function fetchSessionTouchedFiles(
  sessionId: string,
  root: string,
  options: { machine?: string | null; signal?: AbortSignal; key?: string } = {}
): Promise<SessionFileTouch[]> {
  const remoteMachine = resolveRemoteMachine(options.machine);
  const args: Record<string, unknown> = { sessionId };
  if (root.trim()) args.root = root.trim();
  if (remoteMachine) args.machine = remoteMachine;
  const response = await socketClient.call<SessionTouchedFilesResponseDto>(
    'sessionContext',
    'touchedFiles',
    args,
    { signal: options.signal, key: options.key ?? 'sessionContext:touchedFiles' }
  );
  return (response?.files ?? []).map((item) => ({
    path: item.path,
    count: item.count,
    lastTouchedMs: item.lastTouchedMs
  }));
}

/**
 * Non-chat summary of attachments belonging to a session (`.NET` `sessionContext/attachments`).
 */
export async function fetchSessionContextAttachments(
  sessionId: string,
  options: { machine?: string | null; signal?: AbortSignal; key?: string } = {}
): Promise<SessionContextAttachment[]> {
  const remoteMachine = resolveRemoteMachine(options.machine);
  const args: Record<string, unknown> = { sessionId };
  if (remoteMachine) args.machine = remoteMachine;
  const response = await socketClient.call<SessionContextAttachmentsResponseDto>(
    'sessionContext',
    'attachments',
    args,
    { signal: options.signal, key: options.key ?? 'sessionContext:attachments' }
  );
  return (response?.attachments ?? []).map((item) => ({
    id: item.id,
    name: item.name,
    mimeType: item.mimeType,
    path: item.path ?? null,
    previewUrl: item.previewDataUrl ?? null,
    byteLength: item.byteLength ?? null
  }));
}

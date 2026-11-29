/**
 * `.NET` WebSocket reads + typed `backendGap()` boundaries for the Session Context panel.
 * Never touches forbidden Chat RPCs (`rows/*`, `attachments/*`, `config/*`, `drafts/*`).
 */

import {
  backendGap,
  fetchEngineUsage,
  socketClient,
  type EngineUsageTotalsDto
} from '@/shared/api';
import type { SessionContextAttachment, SessionFileTouch } from '../model/sessionContextModel';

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
 * Non-chat summary of files touched by a session's tool calls (`.NET` RPC pending).
 */
export async function fetchSessionTouchedFiles(
  _sessionId: string,
  _root: string,
  _options: { signal?: AbortSignal } = {}
): Promise<SessionFileTouch[]> {
  return backendGap(
    'sessionContext',
    'touchedFiles',
    'mac-command-bar/src/lib/shell/panels/context/SessionContextPanel.svelte'
  );
}

/**
 * Non-chat summary of attachments belonging to a session (`.NET` RPC pending).
 */
export async function fetchSessionContextAttachments(
  _sessionId: string,
  _options: { signal?: AbortSignal } = {}
): Promise<SessionContextAttachment[]> {
  return backendGap(
    'sessionContext',
    'attachments',
    'mac-command-bar/src/lib/shell/panels/context/SessionContextPanel.svelte'
  );
}

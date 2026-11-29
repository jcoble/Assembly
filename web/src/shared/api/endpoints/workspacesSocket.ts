import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface WorkspaceReadDto {
  snapshot?: unknown;
  revision: number;
}

export async function readWorkspaceSnapshot(
  args: { machine: string; sessionId: string; checkoutRoot: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<WorkspaceReadDto> {
  return await socketClient.call<WorkspaceReadDto>('workspaces', 'read', args, { channel: 'bulk', ...options });
}

export async function saveWorkspaceSnapshot(
  args: { machine: string; sessionId: string; checkoutRoot: string; expectedRevision: number; snapshot: unknown },
  options: { signal?: AbortSignal } = {}
): Promise<{ revision: number }> {
  return await socketClient.call<{ revision: number }>('workspaces', 'save', args, { channel: 'bulk', ...options });
}

export function subscribeWorkspaceRevision(
  key: string,
  listener: (event: TopicEvent<{ machine: string; sessionId: string; checkoutRoot: string; revision: number }>) => void
): () => void {
  return socketClient.subscribe('workspaces', listener, { key });
}

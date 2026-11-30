/**
 * Non-chat `.NET` WebSocket reads for the Agents panel (`agents/readChildTranscript`).
 * Never calls or subscribes to Chat `rows/*`.
 */

import { socketClient, socketConnectionStore } from '@/shared/api';

export interface ChildTranscriptEntryDto {
  seq: number;
  role: string;
  text: string;
  toolName?: string | null;
  toolState?: string | null;
  createdAtMs: number;
}

export interface ChildTranscriptSnapshotDto {
  childId: string;
  parentSessionId: string;
  title?: string | null;
  state: string;
  source: string;
  totalEntries: number;
  truncated: boolean;
  entries: ChildTranscriptEntryDto[];
}

function resolveRemoteMachine(machine: string | null | undefined): string | undefined {
  const local = socketConnectionStore.localEngineMachine;
  if (!machine || machine === 'local' || machine === local) return undefined;
  return machine;
}

export async function readChildAgentTranscript(
  args: {
    parentSessionId: string;
    childId: string;
    machine?: string | null;
    limit?: number;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<ChildTranscriptSnapshotDto> {
  const remoteMachine = resolveRemoteMachine(args.machine);
  const payload: Record<string, unknown> = {
    parentSessionId: args.parentSessionId,
    childId: args.childId,
    limit: args.limit ?? 40
  };
  if (remoteMachine) payload.machine = remoteMachine;
  return await socketClient.call<ChildTranscriptSnapshotDto>(
    'agents',
    'readChildTranscript',
    payload,
    options
  );
}

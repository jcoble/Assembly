/**
 * Non-chat `.NET` WebSocket reads and push invalidation for the Agents panel
 * (`agents/readChildTranscript`, `agents/listSubagents`, `agents-childTranscript`, `agents-subagents`).
 * Never calls or subscribes to Chat `rows/*`.
 */

import { socketClient, socketConnectionStore } from '@/shared/api';

export interface ChildTranscriptEntryDto {
  seq: number;
  role: string;
  text: string;
  toolName?: string | null;
  toolState?: string | null;
  toolKind?: string | null;
  command?: string | null;
  durationMs?: number | null;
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

export interface ChildTranscriptUpdateDto {
  childId: string;
  latestSeq: number;
  updatedAtMs: number;
}

export interface SessionSubagentDto {
  childId: string;
  itemId: string;
  title: string;
  description?: string | null;
  state: string;
  stopReason?: string | null;
  error?: string | null;
  seq: number;
  updatedAtMs: number;
  provider?: string | null;
}

export interface SessionSubagentsSnapshotDto {
  parentSessionId: string;
  subagents: SessionSubagentDto[];
}

export interface SessionSubagentsUpdateDto {
  parentSessionId: string;
  latestSeq: number;
  updatedAtMs: number;
}

function resolveRemoteMachine(machine: string | null | undefined): string | undefined {
  const local = socketConnectionStore.localEngineMachine;
  if (!machine || machine === 'local' || machine === local) return undefined;
  return machine;
}

function scopedTopicKey(id: string, machine?: string | null): string {
  const remoteMachine = resolveRemoteMachine(machine);
  return remoteMachine ? `${remoteMachine}::${id}` : id;
}

export async function listSessionSubagents(
  args: {
    parentSessionId: string;
    machine?: string | null;
    limit?: number;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<SessionSubagentsSnapshotDto> {
  const remoteMachine = resolveRemoteMachine(args.machine);
  const payload: Record<string, unknown> = {
    parentSessionId: args.parentSessionId,
    limit: args.limit ?? 100
  };
  if (remoteMachine) payload.machine = remoteMachine;
  return await socketClient.call<SessionSubagentsSnapshotDto>(
    'agents',
    'listSubagents',
    payload,
    options
  );
}

/**
 * Subscribes to lightweight push invalidations when provider-native sub-agents on a parent
 * session start, update, or finish (locally or on a connected remote machine).
 */
export function subscribeSessionSubagents(
  parentSessionId: string,
  onUpdate: (update: SessionSubagentsUpdateDto) => void,
  machine?: string | null
): () => void {
  return socketClient.subscribe<SessionSubagentsUpdateDto>(
    'agents-subagents',
    (event) => {
      if (event.type === 'change' && event.item) {
        onUpdate(event.item);
      }
    },
    { key: scopedTopicKey(parentSessionId, machine) }
  );
}

export async function readChildAgentTranscript(
  args: {
    parentSessionId: string;
    childId: string;
    machine?: string | null;
    limit?: number;
    beforeSeq?: number | null;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<ChildTranscriptSnapshotDto> {
  const remoteMachine = resolveRemoteMachine(args.machine);
  const payload: Record<string, unknown> = {
    parentSessionId: args.parentSessionId,
    childId: args.childId,
    limit: args.limit ?? 200
  };
  if (remoteMachine) payload.machine = remoteMachine;
  if (typeof args.beforeSeq === 'number' && args.beforeSeq > 0) {
    payload.beforeSeq = args.beforeSeq;
  }
  return await socketClient.call<ChildTranscriptSnapshotDto>(
    'agents',
    'readChildTranscript',
    payload,
    options
  );
}

/**
 * Subscribes to lightweight push invalidations for a single child agent transcript
 * (locally or forwarded from a connected remote machine).
 * Callers must dispose the returned unsubscribe function when leaving the transcript view.
 */
export function subscribeChildTranscriptUpdates(
  childId: string,
  onUpdate: (update: ChildTranscriptUpdateDto) => void,
  machine?: string | null
): () => void {
  return socketClient.subscribe<ChildTranscriptUpdateDto>(
    'agents-childTranscript',
    (event) => {
      if (event.type === 'change' && event.item) {
        onUpdate(event.item);
      }
    },
    { key: scopedTopicKey(childId, machine) }
  );
}

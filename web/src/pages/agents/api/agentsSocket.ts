/**
 * Non-chat `.NET` WebSocket reads and push invalidation for the Agents panel
 * (`agents/readChildTranscript` + `agents-childTranscript`).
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
 * Subscribes to lightweight push invalidations for a single child agent transcript.
 * Callers must dispose the returned unsubscribe function when leaving the transcript view.
 */
export function subscribeChildTranscriptUpdates(
  childId: string,
  onUpdate: (update: ChildTranscriptUpdateDto) => void
): () => void {
  return socketClient.subscribe<ChildTranscriptUpdateDto>(
    'agents-childTranscript',
    (event) => {
      if (event.type === 'change' && event.item) {
        onUpdate(event.item);
      }
    },
    { key: childId }
  );
}

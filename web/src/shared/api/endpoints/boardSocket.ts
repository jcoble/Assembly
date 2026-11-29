import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export function subscribeBoard(
  listener: (event: TopicEvent<{ machineId: string; taskKey: string; revision: number; seq: number }>) => void
): () => void {
  return socketClient.subscribe('board', listener);
}

export async function fetchBoardPage(args: { project?: string; state?: string; cursor?: string } = {}, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('board', 'page', { ...args }, options);
}

export async function fetchBoardChanges(afterSeq: number, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('board', 'changes', { afterSeq }, options);
}

export async function fetchBoardTask(args: { machineId: string; taskKey: string; beforeSeq?: number; questionCursor?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('board', 'task', { ...args }, options);
}

export async function answerBoardQuestion(args: { machineId: string; taskKey: string; questionKey: string; generation: number; answerKey: string; answer: unknown }, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('board', 'answer', args, options);
}

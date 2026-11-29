import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';
import type { GitOperationStatusDto } from './gitDto';

export async function fetchGitOperationHost(args: Record<string, unknown>, options: { signal?: AbortSignal } = {}): Promise<{ instanceId: string; machine: string }> {
  return await socketClient.call('git', 'operation_host', args, options);
}

export async function startGitOperation(args: Record<string, unknown>, options: { signal?: AbortSignal } = {}): Promise<GitOperationStatusDto> {
  return await socketClient.call<GitOperationStatusDto>('git', 'start', args, options);
}

export async function fetchGitOperationStatus(args: Record<string, unknown>, options: { signal?: AbortSignal } = {}): Promise<GitOperationStatusDto> {
  return await socketClient.call<GitOperationStatusDto>('git', 'operation', args, options);
}

export async function cancelGitOperation(args: Record<string, unknown>): Promise<void> {
  await socketClient.call('git', 'cancel', args);
}

export async function releaseGitOperation(args: Record<string, unknown>): Promise<void> {
  await socketClient.call('git', 'release', args);
}

export function subscribeGitOperation(
  machine: string,
  operationId: string,
  listener: (event: TopicEvent<GitOperationStatusDto>) => void
): () => void {
  return socketClient.subscribe<GitOperationStatusDto>('gitOperation', listener, {
    key: `${machine}/${operationId}`
  });
}

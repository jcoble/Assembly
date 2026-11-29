import { socketClient } from '../socket/socketClient';

export async function fetchAgentMailPage(args: Record<string, unknown>, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('messages', 'page', args, options);
}

export async function fetchAgentMailCount(args: Record<string, unknown>, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('messages', 'count', args, options);
}

export async function fetchAgentMailBody(args: { messageId: string; machine: string }, options: { signal?: AbortSignal } = {}): Promise<unknown> {
  return await socketClient.call('messages', 'body', args, { channel: 'bulk', ...options });
}

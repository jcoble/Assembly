import { bytesToBase64 } from '../bulk-transfer/bulkTransfer.ts';
import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export const TERMINAL_READ_LIMIT = 1024 * 1024;
export const TERMINAL_REPLAY_MAX_BYTES = 4 * 1024 * 1024;

const utf8Encoder = new TextEncoder();

export function encodeTerminalInput(text: string): string {
  return bytesToBase64(utf8Encoder.encode(text));
}

export function decodeTerminalBytes(base64: string | null | undefined): Uint8Array {
  if (!base64) return new Uint8Array(0);
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

export interface TerminalInfoDto {
  id: string;
  cwd: string;
  shell: string;
  command?: string | null;
  cols: number;
  rows: number;
  pid: number;
  owner?: string | null;
  startedAt: string;
  exitCode?: number | null;
}

export interface TerminalOutputDto {
  seq?: number | null;
  prevSeq?: number | null;
  data?: string | null;
  exit?: number | null;
  unavailable?: 'connection_lost' | 'terminal_missing' | 'source_changed' | null;
}

export interface TerminalReadDto {
  offset: number;
  end: number;
  data: string;
}

export async function startTerminal(
  args: { owner?: string; cwd?: string; shell?: string; command?: string; cols?: number; rows?: number },
  options: { signal?: AbortSignal } = {}
): Promise<TerminalInfoDto> {
  return await socketClient.call<TerminalInfoDto>('terminal', 'start', args, { channel: 'terminal', signal: options.signal });
}

export async function fetchTerminals(
  owner?: string,
  options: { signal?: AbortSignal } = {}
): Promise<TerminalInfoDto[]> {
  return await socketClient.call<TerminalInfoDto[]>('terminal', 'list', owner ? { owner } : {}, { channel: 'terminal', signal: options.signal });
}

export async function writeTerminal(terminal: string, data: string): Promise<void> {
  await socketClient.call('terminal', 'write', { terminal, data }, { channel: 'terminal' });
}

export async function resizeTerminal(terminal: string, cols: number, rows: number): Promise<void> {
  await socketClient.call('terminal', 'resize', { terminal, cols, rows }, { channel: 'terminal' });
}

export async function readTerminal(
  terminal: string,
  offset: number,
  options: { signal?: AbortSignal } = {}
): Promise<TerminalReadDto> {
  return await socketClient.call<TerminalReadDto>('terminal', 'read', { terminal, offset }, { channel: 'terminal', signal: options.signal });
}

export async function closeTerminal(terminal: string): Promise<void> {
  await socketClient.call('terminal', 'close', { terminal }, { channel: 'terminal' });
}

export function subscribeTerminalOutput(
  terminal: string,
  listener: (event: TopicEvent<TerminalOutputDto>) => void
): () => void {
  return socketClient.subscribe<TerminalOutputDto>('terminal', listener, { key: terminal, channel: 'terminal' });
}

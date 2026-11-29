import assert from 'node:assert/strict';
import test from 'node:test';
import type { TerminalInfoDto, TerminalOutputDto, TerminalReadDto, TopicEvent } from '@/shared/api';
import {
  createTerminalSessionClient,
  type TerminalSessionSnapshot,
  type TerminalSessionTransport,
  type TerminalStartRequest
} from './terminalSessionClient.ts';

const decoder = new TextDecoder();

function toBase64(text: string): string {
  return Buffer.from(text, 'utf8').toString('base64');
}

function fromBase64(base64: string | null | undefined): Uint8Array {
  if (!base64) return new Uint8Array(0);
  return new Uint8Array(Buffer.from(base64, 'base64'));
}

function makeFakeTransport(overrides: Partial<TerminalSessionTransport> = {}) {
  const calls: string[] = [];
  const listeners = new Map<string, (event: TopicEvent<TerminalOutputDto>) => void>();
  let unsubCount = 0;

  const transport: TerminalSessionTransport = {
    async start(args: TerminalStartRequest): Promise<TerminalInfoDto> {
      calls.push(`start:${args.owner ?? args.cwd ?? ''}`);
      return {
        id: 'assembly-remote-terminal://workbox-test/term-1',
        cwd: args.cwd ?? '/repo',
        shell: '/bin/bash',
        cols: args.cols ?? 80,
        rows: args.rows ?? 24,
        pid: 1234,
        owner: args.owner ?? null,
        startedAt: '2026-11-29T00:00:00Z',
        exitCode: null
      };
    },
    async read(_terminal: string, offset: number): Promise<TerminalReadDto> {
      calls.push(`read:${offset}`);
      return { offset, end: offset, data: '' };
    },
    async write(terminal: string, base64Data: string): Promise<void> {
      calls.push(`write:${terminal}:${decoder.decode(fromBase64(base64Data))}`);
    },
    async resize(terminal: string, cols: number, rows: number): Promise<void> {
      calls.push(`resize:${terminal}:${cols}x${rows}`);
    },
    async close(terminal: string): Promise<void> {
      calls.push(`close:${terminal}`);
    },
    subscribe(terminal: string, listener: (event: TopicEvent<TerminalOutputDto>) => void): () => void {
      calls.push(`sub:${terminal}`);
      listeners.set(terminal, listener);
      return () => {
        unsubCount += 1;
        listeners.delete(terminal);
      };
    },
    encodeInput: toBase64,
    decodeBytes: fromBase64,
    errorCode: (err) =>
      err && typeof err === 'object' && 'code' in err ? String((err as { code: unknown }).code) : null,
    isAbortError: (err) =>
      err instanceof Error && (err.name === 'AbortError' || (err as { code?: string }).code === 'cancelled'),
    isConnectionLostError: (err) =>
      Boolean(err && typeof err === 'object' && (err as { connectionLost?: boolean }).connectionLost),
    ...overrides
  };

  return {
    transport,
    calls,
    emit(terminal: string, event: TopicEvent<TerminalOutputDto>): void {
      listeners.get(terminal)?.(event);
    },
    get unsubCount(): number {
      return unsubCount;
    },
    get activeSubs(): number {
      return listeners.size;
    }
  };
}

test('subscribes before paged terminal/read and deduplicates overlapping live bytes and empty boundary markers', async () => {
  const chunks: string[] = [];
  let readPage = 0;

  const harness = makeFakeTransport({
    async read(terminal, offset): Promise<TerminalReadDto> {
      harness.calls.push(`read:${offset}`);
      readPage += 1;
      if (readPage === 1) {
        // Simulate a live remote boundary marker and an overlapping chunk arriving mid-replay.
        harness.emit(terminal, { type: 'change', key: terminal, item: { seq: 10, prevSeq: 10, data: '' } });
        harness.emit(terminal, {
          type: 'change',
          key: terminal,
          item: { seq: 13, prevSeq: 9, data: toBase64('ld!\n') }
        });
        return { offset: 0, end: 10, data: toBase64('hello ') };
      }
      return { offset: 6, end: 10, data: toBase64('worl') };
    }
  });

  const client = createTerminalSessionClient({
    transport: harness.transport,
    onBytes(bytes) {
      chunks.push(decoder.decode(bytes));
    }
  });

  await client.attach({ owner: 'sess-1', cols: 100, rows: 30 });

  assert.equal(harness.calls[0], 'start:sess-1');
  assert.equal(harness.calls[1], 'sub:assembly-remote-terminal://workbox-test/term-1');
  assert.equal(harness.calls[2], 'read:0');
  assert.equal(harness.calls[3], 'read:6');
  assert.equal(chunks.join(''), 'hello world!\n');
  assert.equal(client.snapshot.state, 'ready');
  assert.equal(client.snapshot.exitCode, null);

  client.dispose();
  assert.equal(harness.activeSubs, 0);
  assert.equal(harness.unsubCount, 1);
});

test('disposing mid-attach aborts cleanly without writing output or leaking subscriptions', async () => {
  const chunks: string[] = [];
  let releaseRead!: () => void;

  const harness = makeFakeTransport({
    async read(_terminal, offset, options): Promise<TerminalReadDto> {
      return await new Promise<TerminalReadDto>((resolve, reject) => {
        options?.signal?.addEventListener('abort', () => {
          reject(Object.assign(new Error('aborted'), { code: 'cancelled' }));
        });
        releaseRead = () => resolve({ offset, end: 5, data: toBase64('hello') });
      });
    }
  });

  const client = createTerminalSessionClient({
    transport: harness.transport,
    onBytes(bytes) {
      chunks.push(decoder.decode(bytes));
    }
  });

  const pending = client.attach({ owner: 'sess-abort' });
  await Promise.resolve();
  await Promise.resolve();
  client.dispose();
  releaseRead?.();
  await pending;

  assert.equal(chunks.length, 0);
  assert.equal(harness.activeSubs, 0);
  assert.equal(harness.unsubCount, 1);
  // Dispose must never call terminal/close — backend PTY stays alive for re-attach.
  assert.equal(harness.calls.some((call) => call.startsWith('close:')), false);
});

test('distinguishes uncertain and unavailable states from observed exitCode and recovers on reconnect', async () => {
  const chunks: string[] = [];
  const snapshots: TerminalSessionSnapshot[] = [];
  const terminalId = 'assembly-remote-terminal://workbox-test/term-1';
  let reconnectReads = 0;

  const harness = makeFakeTransport({
    async read(_terminal, offset): Promise<TerminalReadDto> {
      reconnectReads += 1;
      if (reconnectReads === 1) {
        return { offset: 0, end: 3, data: toBase64('abc') };
      }
      return { offset, end: offset + 3, data: toBase64('def') };
    }
  });

  const client = createTerminalSessionClient({
    transport: harness.transport,
    onBytes(bytes) {
      chunks.push(decoder.decode(bytes));
    },
    onSnapshot(snap) {
      snapshots.push(snap);
    }
  });

  await client.attach({ owner: 'sess-reconnect' });
  // Initial topic state acknowledgement does not trigger extra read.
  harness.emit(terminalId, { type: 'state', seq: 1, items: [] });
  assert.equal(reconnectReads, 1);

  // Connection drop transitions to unavailable without fabricating an exitCode.
  harness.emit(terminalId, { type: 'change', key: terminalId, item: { unavailable: 'connection_lost' } });
  assert.equal(client.snapshot.state, 'unavailable');
  assert.equal(client.snapshot.unavailableReason, 'connection_lost');
  assert.equal(client.snapshot.exitCode, null);

  // Subsequent state event (socket reconnected) catches up from offset 3 and restores ready.
  harness.emit(terminalId, { type: 'state', seq: 2, items: [] });
  await Promise.resolve();
  await Promise.resolve();
  assert.equal(reconnectReads, 2);
  assert.equal(chunks.join(''), 'abcdef');
  assert.equal(client.snapshot.state, 'ready');
  assert.equal(client.snapshot.exitCode, null);

  // Uncertain error on write never invents an exitCode.
  client.markUncertain('WebSocket dropped');
  assert.equal(client.snapshot.state, 'uncertain');
  assert.equal(client.snapshot.exitCode, null);

  // Observed exit row records numeric exitCode and transitions to ended.
  harness.emit(terminalId, { type: 'change', key: terminalId, item: { seq: 7, prevSeq: 6, exit: 42 } });
  assert.equal(client.snapshot.state, 'ended');
  assert.equal(client.snapshot.exitCode, 42);
  assert.ok(snapshots.length > 0);

  client.dispose();
});

test('reconciles exited and missing terminal metadata via terminal/list on reconnect', async () => {
  const terminalId = 'assembly-remote-terminal://workbox-test/term-1';
  let listMode: 'running' | 'exited' | 'missing' = 'exited';
  const listedOwners: Array<string | undefined> = [];

  const harness = makeFakeTransport({
    async list(owner): Promise<TerminalInfoDto[]> {
      listedOwners.push(owner);
      if (listMode === 'missing') return [];
      return [
        {
          id: terminalId,
          cwd: '/repo',
          shell: '/bin/bash',
          cols: 80,
          rows: 24,
          pid: 1234,
          owner: owner ?? null,
          startedAt: '2026-11-29T00:00:00Z',
          exitCode: listMode === 'exited' ? 137 : null
        }
      ];
    }
  });

  const client = createTerminalSessionClient({
    transport: harness.transport,
    onBytes() {}
  });

  await client.attach({ owner: 'sess-exit-reconnect' });
  // Initial state ack, then socket drops while shell exits on the backend.
  harness.emit(terminalId, { type: 'state', seq: 1, items: [] });
  harness.emit(terminalId, { type: 'change', key: terminalId, item: { unavailable: 'connection_lost' } });
  assert.equal(client.snapshot.state, 'unavailable');

  // Reconnect triggers catch-up + terminal/list reconciliation and observes exitCode 137.
  harness.emit(terminalId, { type: 'state', seq: 2, items: [] });
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
  assert.deepEqual(listedOwners, ['sess-exit-reconnect']);
  assert.equal(client.snapshot.state, 'ended');
  assert.equal(client.snapshot.exitCode, 137);
  client.dispose();

  // Separate client: terminal disappeared during disconnect -> terminal_missing + unsubscribed.
  listMode = 'missing';
  const missingClient = createTerminalSessionClient({
    transport: harness.transport,
    onBytes() {}
  });
  await missingClient.attach({ owner: 'sess-missing-reconnect' });
  harness.emit(terminalId, { type: 'state', seq: 1, items: [] });
  harness.emit(terminalId, { type: 'state', seq: 2, items: [] });
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
  assert.equal(missingClient.snapshot.state, 'unavailable');
  assert.equal(missingClient.snapshot.unavailableReason, 'terminal_missing');
  assert.equal(missingClient.snapshot.exitCode, null);
  assert.equal(harness.activeSubs, 0);
  missingClient.dispose();
});

test('disposing mid-start closes orphaned unowned folder-view terminals without closing owned ones', async () => {
  let releaseStart!: (info: TerminalInfoDto) => void;
  const harness = makeFakeTransport({
    async start(): Promise<TerminalInfoDto> {
      return await new Promise<TerminalInfoDto>((resolve) => {
        releaseStart = resolve;
      });
    }
  });

  const client = createTerminalSessionClient({
    transport: harness.transport,
    onBytes() {}
  });

  const pending = client.attach({ cwd: '/tmp/folder-view' });
  await Promise.resolve();
  client.dispose();
  releaseStart({
    id: 'local-unowned-9',
    cwd: '/tmp/folder-view',
    shell: '/bin/bash',
    cols: 80,
    rows: 24,
    pid: 999,
    owner: null,
    startedAt: '2026-11-29T00:00:00Z',
    exitCode: null
  });
  await pending;
  await Promise.resolve();

  assert.equal(harness.calls.includes('close:local-unowned-9'), true);
});

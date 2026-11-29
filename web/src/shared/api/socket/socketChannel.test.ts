import assert from 'node:assert/strict';
import test from 'node:test';
import { isSocketAbort } from './socketCallError.ts';
import { SocketChannel, type WebSocketLike } from './socketChannel.ts';
import type { BackendBootstrap } from './socketFrames.ts';

class FakeWebSocket implements WebSocketLike {
  readyState = 0;
  onopen: ((event: Event) => unknown) | null = null;
  onmessage: ((event: MessageEvent) => unknown) | null = null;
  onerror: ((event: Event) => unknown) | null = null;
  onclose: ((event: CloseEvent) => unknown) | null = null;
  sent: Record<string, unknown>[] = [];
  closed = false;

  send(data: string): void {
    this.sent.push(JSON.parse(data) as Record<string, unknown>);
  }

  close(): void {
    this.closed = true;
    this.readyState = 3;
  }

  open(): void {
    this.readyState = 1;
    this.onopen?.(new Event('open'));
  }

  receive(frame: Record<string, unknown>): void {
    this.onmessage?.(new MessageEvent('message', { data: JSON.stringify(frame) }));
  }

  drop(code = 1006, reason = 'dropped'): void {
    this.readyState = 3;
    this.onclose?.({ code, reason } as CloseEvent);
  }
}

const BOOTSTRAP: BackendBootstrap = {
  url: 'ws://127.0.0.1:4200/socket',
  bulkUrl: 'ws://127.0.0.1:4200/socket/bulk',
  terminalUrl: 'ws://127.0.0.1:4200/socket/terminal',
  port: 4200,
  token: 'secret'
};

test('SocketChannel supersedes keyed calls with cancel frame and aborts via AbortSignal', async () => {
  const sockets: FakeWebSocket[] = [];
  let seq = 0;
  const channel = new SocketChannel(
    (b) => b.url,
    () => ++seq,
    undefined,
    () => {
      const ws = new FakeWebSocket();
      sockets.push(ws);
      return ws;
    }
  );

  channel.connect(BOOTSTRAP);
  const ws = sockets[0];
  ws.open();
  assert.equal(ws.sent[0].t, 'hello');
  ws.receive({ t: 'welcome', protocol: 1, machine: 'mac' });

  const first = channel.call('files', 'search', { query: 'a' }, undefined, 'search');
  const second = channel.call('files', 'search', { query: 'ab' }, undefined, 'search');

  await assert.rejects(first, (err: unknown) => isSocketAbort(err));

  const cancelFrame = ws.sent.find((f) => f.t === 'cancel');
  assert.ok(cancelFrame, 'expected cancel frame for superseded keyed call');
  const secondCall = ws.sent.find((f) => f.t === 'call' && (f.args as { query?: string })?.query === 'ab');
  assert.ok(secondCall);
  ws.receive({ t: 'result', id: secondCall.id, result: { hits: 2 } });
  assert.deepEqual(await second, { hits: 2 });

  const ac = new AbortController();
  const third = channel.call('files', 'list', {}, ac.signal);
  ac.abort();
  await assert.rejects(third, (err: unknown) => isSocketAbort(err));

  channel.dispose();
});

test('SocketChannel stops reconnecting on auth refusal (4401) and re-subscribes topics on normal reconnect', () => {
  const sockets: FakeWebSocket[] = [];
  const statuses: string[] = [];
  let seq = 0;
  const channel = new SocketChannel(
    (b) => b.url,
    () => ++seq,
    (snap) => statuses.push(snap.status),
    () => {
      const ws = new FakeWebSocket();
      sockets.push(ws);
      return ws;
    }
  );

  const events: unknown[] = [];
  const unsub = channel.subscribe('sessions', (ev) => events.push(ev));
  channel.connect(BOOTSTRAP);
  sockets[0].open();
  sockets[0].receive({ t: 'welcome', protocol: 1, machine: 'mac' });

  const sub1 = sockets[0].sent.find((f) => f.t === 'sub' && f.topic === 'sessions');
  assert.ok(sub1);
  sockets[0].receive({ t: 'change', sub: sub1.id, key: 's1', item: { id: 's1' } });
  assert.equal(events.length, 1);

  // Refused connection transitions straight to 'refused' without reconnect loop.
  sockets[0].drop(4401, 'bad token');
  assert.equal(statuses.at(-1), 'refused');

  // New token bootstrap connects cleanly and re-sends active subscription.
  channel.connect({ ...BOOTSTRAP, token: 'rotated' });
  sockets[1].open();
  sockets[1].receive({ t: 'welcome', protocol: 1, machine: 'mac' });
  const sub2 = sockets[1].sent.find((f) => f.t === 'sub' && f.topic === 'sessions');
  assert.ok(sub2);

  unsub();
  channel.dispose();
});

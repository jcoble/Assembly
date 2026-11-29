import assert from 'node:assert/strict';
import test from 'node:test';
import { watchBackendBootstrap, type BootstrapHost } from './backendBootstrap.ts';
import type { BackendBootstrap } from './socketFrames.ts';

function makeBootstrap(port: number, token: string): BackendBootstrap {
  return {
    url: `ws://127.0.0.1:${port}/socket`,
    bulkUrl: `ws://127.0.0.1:${port}/socket/bulk`,
    terminalUrl: `ws://127.0.0.1:${port}/socket/terminal`,
    port,
    token
  };
}

test('watchBackendBootstrap registers listener before read, sends unconditional push request, and dedupes', () => {
  const order: string[] = [];
  const pushRef: { current: ((b: BackendBootstrap | null) => void) | null } = { current: null };
  const stale = makeBootstrap(4100, 'tok-old');
  const fresh = makeBootstrap(4101, 'tok-new');

  const host: BootstrapHost = {
    addReadyListener(listener) {
      order.push('addListener');
      pushRef.current = listener;
      return () => {
        order.push('removeListener');
        pushRef.current = null;
      };
    },
    readWindowBootstrap() {
      order.push('readWindow');
      return stale;
    },
    requestBackendPush() {
      order.push('requestPush');
      // Host synchronously pushes stale duplicate then fresh restarted endpoint.
      pushRef.current?.(stale);
      pushRef.current?.(fresh);
    }
  };

  const received: BackendBootstrap[] = [];
  const stop = watchBackendBootstrap((b) => received.push(b), host);

  assert.deepEqual(order, ['addListener', 'readWindow', 'requestPush']);
  assert.deepEqual(
    received.map((b) => `${b.port}:${b.token}`),
    ['4100:tok-old', '4101:tok-new']
  );

  stop();
  pushRef.current?.(makeBootstrap(4102, 'tok-after-dispose'));
  assert.equal(received.length, 2);
  assert.equal(order.at(-1), 'removeListener');
});

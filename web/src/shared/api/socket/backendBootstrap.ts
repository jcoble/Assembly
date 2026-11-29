/**
 * Push-only backend bootstrap discovery — ZERO polling timers.
 *
 * Order:
 *   1. Attach the `assembly:backend-ready` listener.
 *   2. Read `window.__BACKEND__` (or `?port=&token=` for browser dev) and deliver if present.
 *   3. Always send ONE unconditional `{ t: 'ready' }` IPC so Rust's `SharedWebView::push_backend`
 *      pushes the latest endpoint (handles backend restart + page reload where init_script is stale).
 *
 * Identical `{ url, token }` notifications are deduplicated.
 */

import type { BackendBootstrap } from './socketFrames.ts';

export interface BootstrapHost {
  readWindowBootstrap: () => BackendBootstrap | null;
  addReadyListener: (listener: (bootstrap: BackendBootstrap | null) => void) => () => void;
  requestBackendPush: () => void;
}

export function readBootstrapFromBrowser(): BackendBootstrap | null {
  if (typeof window === 'undefined') return null;
  if (window.__BACKEND__?.url && window.__BACKEND__?.token) {
    return window.__BACKEND__;
  }
  const params = new URLSearchParams(window.location.search);
  const portRaw = params.get('port');
  const token = params.get('token');
  if (portRaw && token) {
    const port = Number(portRaw);
    if (Number.isInteger(port) && port > 0 && port <= 65535) {
      return {
        url: `ws://127.0.0.1:${port}/socket`,
        bulkUrl: `ws://127.0.0.1:${port}/socket/bulk`,
        terminalUrl: `ws://127.0.0.1:${port}/socket/terminal`,
        port,
        token
      };
    }
  }
  return null;
}

export function createBrowserBootstrapHost(requestPush: () => void): BootstrapHost {
  return {
    readWindowBootstrap: readBootstrapFromBrowser,
    addReadyListener(listener) {
      if (typeof window === 'undefined') return () => {};
      const onReady = (event: Event) => {
        const detail = (event as CustomEvent<BackendBootstrap>).detail ?? readBootstrapFromBrowser();
        listener(detail);
      };
      window.addEventListener('assembly:backend-ready', onReady);
      return () => window.removeEventListener('assembly:backend-ready', onReady);
    },
    requestBackendPush: requestPush
  };
}

export function watchBackendBootstrap(
  onBootstrap: (bootstrap: BackendBootstrap) => void,
  host: BootstrapHost
): () => void {
  let lastKey = '';
  let disposed = false;

  const deliver = (bootstrap: BackendBootstrap | null) => {
    if (disposed || !bootstrap?.url || !bootstrap?.token) return;
    const key = `${bootstrap.url}::${bootstrap.token}`;
    if (key === lastKey) return;
    lastKey = key;
    onBootstrap(bootstrap);
  };

  // 1. Listener first so no push is missed.
  const removeListener = host.addReadyListener(deliver);
  // 2. Immediate bootstrap (if init_script or URL query supplied it).
  deliver(host.readWindowBootstrap());
  // 3. Unconditional one-shot push request to refresh stale init_script after backend restarts.
  host.requestBackendPush();

  return () => {
    disposed = true;
    removeListener();
  };
}

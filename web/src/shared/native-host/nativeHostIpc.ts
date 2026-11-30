/**
 * Typed IPC bridge from SvelteKit to Assembly's GPUIKit PassthroughSurface
 * (desktop/src/core/native_views/passthrough_surface.rs::HybridIpcMessage).
 */

export function postHybridIpc(payload: Record<string, unknown>): void {
  if (typeof window === 'undefined' || !window.ipc?.postMessage) return;
  window.ipc.postMessage(JSON.stringify(payload));
}

export function requestBackendPush(): void {
  postHybridIpc({ t: 'ready' });
}

export function selectNativeSession(id: string, machine?: string | null): void {
  postHybridIpc({
    t: 'select_session',
    id,
    machine: machine ?? null
  });
}

export function openNativeNewSession(): void {
  postHybridIpc({ t: 'new_session' });
}

export function focusNativeWebView(): void {
  postHybridIpc({ t: 'focus_web' });
}

/**
 * Opens an external `http://` or `https://` URL in the OS browser via the native GPUI host,
 * falling back to `window.open` only when running standalone outside the native host.
 */
export function openExternalUrl(url: string): void {
  if (typeof window === 'undefined' || !url) return;
  if (window.ipc?.postMessage) {
    postHybridIpc({ t: 'open_external_url', url });
    return;
  }
  window.open(url, '_blank', 'noopener,noreferrer');
}

export type HybridHostEvent =
  | {
      type: 'sessionCommitted';
      id: string;
      machine: string | null;
      readOnly: boolean;
      offlineCached: boolean;
    }
  | {
      type: 'sessionOpenFailed';
      id: string | null;
      code: string;
      message: string;
    };

type HybridHostListener = (event: HybridHostEvent) => void;

const hostListeners = new Set<HybridHostListener>();

function dispatchOAuthCallbackIfMatched(raw: unknown): boolean {
  if (typeof window === 'undefined' || !raw || typeof raw !== 'object') return false;
  const candidate = raw as Record<string, unknown>;
  if (
    candidate.type === 'oauthCallback' &&
    (candidate.event === 'assembly:github-oauth' || candidate.event === 'assembly:notion-oauth') &&
    typeof candidate.state === 'string' &&
    typeof candidate.claimCode === 'string' &&
    candidate.state.length > 0 &&
    candidate.claimCode.length > 0
  ) {
    window.dispatchEvent(
      new CustomEvent(candidate.event, {
        detail: { state: candidate.state, claimCode: candidate.claimCode }
      })
    );
    return true;
  }
  return false;
}

function parseHybridHostEvent(raw: unknown): HybridHostEvent | null {
  if (!raw || typeof raw !== 'object') return null;
  const candidate = raw as Record<string, unknown>;
  if (candidate.type === 'sessionCommitted' && typeof candidate.id === 'string') {
    return {
      type: 'sessionCommitted',
      id: candidate.id,
      machine: typeof candidate.machine === 'string' ? candidate.machine : null,
      readOnly: Boolean(candidate.readOnly),
      offlineCached: Boolean(candidate.offlineCached)
    };
  }
  if (
    candidate.type === 'sessionOpenFailed' &&
    typeof candidate.code === 'string' &&
    typeof candidate.message === 'string'
  ) {
    return {
      type: 'sessionOpenFailed',
      id: typeof candidate.id === 'string' ? candidate.id : null,
      code: candidate.code,
      message: candidate.message
    };
  }
  return null;
}

function ensureHostSyncGlobal(): void {
  if (typeof window === 'undefined' || window.__assemblyHybridSync) return;
  window.__assemblyHybridSync = (raw: unknown) => {
    if (dispatchOAuthCallbackIfMatched(raw)) return;
    const parsed = parseHybridHostEvent(raw);
    if (!parsed) return;
    for (const listener of hostListeners) {
      listener(parsed);
    }
  };
}

/**
 * Subscribes to native GPUIKit `HybridFrame` sync events (`sessionCommitted`, `sessionOpenFailed`).
 */
export function subscribeHybridHostEvents(listener: HybridHostListener): () => void {
  ensureHostSyncGlobal();
  hostListeners.add(listener);
  return () => {
    hostListeners.delete(listener);
  };
}

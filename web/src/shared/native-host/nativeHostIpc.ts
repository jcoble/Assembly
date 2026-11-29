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

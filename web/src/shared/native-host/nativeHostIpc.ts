/**
 * Typed IPC bridge from SvelteKit to Assembly's GPUIKit PassthroughSurface
 * (desktop/src/core/native_views/passthrough_surface.rs::HybridIpcMessage).
 */

import { createPendingRequestBridge } from '../api/socket/socketChannel';

export function hasNativeHostIpc(): boolean {
  return typeof window !== 'undefined' && Boolean(window.ipc?.postMessage);
}

export function postHybridIpc(payload: Record<string, unknown>): void {
  if (!hasNativeHostIpc()) return;
  window.ipc!.postMessage(JSON.stringify(payload));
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

export function openNativeNewSession(projectId?: string | null): void {
  postHybridIpc({
    t: 'new_session',
    project_id: projectId ?? null
  });
}

export function focusNativeWebView(): void {
  postHybridIpc({ t: 'focus_web' });
}

export function notifyProviderSignedIn(): void {
  postHybridIpc({ t: 'provider_signed_in' });
}

export interface NativeAppearanceSync {
  themeId: string;
  appFontSize: number;
  uiFontId: string;
  monoFontId: string;
  canvasColor?: string | null;
}

export function syncNativeAppearance(appearance: NativeAppearanceSync): void {
  postHybridIpc({
    t: 'sync_appearance',
    theme_id: appearance.themeId,
    app_font_size: appearance.appFontSize,
    ui_font_id: appearance.uiFontId,
    mono_font_id: appearance.monoFontId,
    canvas_color: appearance.canvasColor ?? null
  });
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

export class NativeBrowserIpcError extends Error {
  readonly code: string;

  constructor(code: string, message: string) {
    super(message);
    this.name = 'NativeBrowserIpcError';
    this.code = code;
  }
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
    }
  | {
      type: 'openFile';
      sessionId: string;
      path: string;
      line: number | null;
      column: number | null;
      machine: string | null;
    }
  | {
      type: 'openDiff';
      sessionId: string;
      path: string;
      machine: string | null;
    }
  | {
      type: 'openNotionTask';
      taskId: string | null;
      url: string | null;
    }
  | {
      type: 'openBrowser';
      url: string;
    }
  | {
      type: 'openPullRequest';
      repo: string;
      number: number;
      url: string;
    }
  | {
      type: 'openProviderSignIn';
      machine: string;
      machineLabel: string;
      provider: string;
      providerName: string;
      providerTargetId: string;
      accountContext: string;
    };

export type NativeBrowserHostEvent =
  | { type: 'browserNavigation'; event: Record<string, unknown> }
  | { type: 'browserElementSelected'; event: Record<string, unknown> }
  | { type: 'browserTabClosed'; event: Record<string, unknown> };

type HybridHostListener = (event: HybridHostEvent) => void;
type BrowserHostListener = (event: NativeBrowserHostEvent) => void;

const hostListeners = new Set<HybridHostListener>();
const browserListeners = new Set<BrowserHostListener>();
const browserRequests = createPendingRequestBridge();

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

function dispatchBrowserSyncIfMatched(raw: unknown): boolean {
  if (!raw || typeof raw !== 'object') return false;
  const candidate = raw as Record<string, unknown>;
  if (candidate.type === 'browserResponse' && typeof candidate.requestId === 'number') {
    if (candidate.ok === true) {
      browserRequests.resolve(candidate.requestId, candidate.result);
    } else {
      const code = typeof candidate.code === 'string' ? candidate.code : 'native';
      const message =
        typeof candidate.error === 'string' ? candidate.error : 'Browser host command failed';
      browserRequests.reject(candidate.requestId, new NativeBrowserIpcError(code, message));
    }
    return true;
  }
  if (
    (candidate.type === 'browserNavigation' ||
      candidate.type === 'browserElementSelected' ||
      candidate.type === 'browserTabClosed') &&
    candidate.event &&
    typeof candidate.event === 'object'
  ) {
    const parsed: NativeBrowserHostEvent = {
      type: candidate.type,
      event: candidate.event as Record<string, unknown>
    };
    for (const listener of browserListeners) {
      listener(parsed);
    }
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
  if (candidate.type === 'openFile' && typeof candidate.path === 'string') {
    return {
      type: 'openFile',
      sessionId: typeof candidate.sessionId === 'string' ? candidate.sessionId : '',
      path: candidate.path,
      line: typeof candidate.line === 'number' ? candidate.line : null,
      column: typeof candidate.column === 'number' ? candidate.column : null,
      machine: typeof candidate.machine === 'string' ? candidate.machine : null
    };
  }
  if (candidate.type === 'openDiff' && typeof candidate.path === 'string') {
    return {
      type: 'openDiff',
      sessionId: typeof candidate.sessionId === 'string' ? candidate.sessionId : '',
      path: candidate.path,
      machine: typeof candidate.machine === 'string' ? candidate.machine : null
    };
  }
  if (candidate.type === 'openNotionTask') {
    const taskId = typeof candidate.taskId === 'string' ? candidate.taskId : null;
    const url = typeof candidate.url === 'string' ? candidate.url : null;
    if (taskId || url) {
      return { type: 'openNotionTask', taskId, url };
    }
  }
  if (candidate.type === 'openBrowser' && typeof candidate.url === 'string') {
    return { type: 'openBrowser', url: candidate.url };
  }
  if (
    candidate.type === 'openPullRequest' &&
    typeof candidate.repo === 'string' &&
    typeof candidate.number === 'number' &&
    typeof candidate.url === 'string'
  ) {
    return {
      type: 'openPullRequest',
      repo: candidate.repo,
      number: candidate.number,
      url: candidate.url
    };
  }
  if (
    candidate.type === 'openProviderSignIn' &&
    typeof candidate.machine === 'string' &&
    typeof candidate.provider === 'string' &&
    typeof candidate.providerTargetId === 'string'
  ) {
    return {
      type: 'openProviderSignIn',
      machine: candidate.machine,
      machineLabel: typeof candidate.machineLabel === 'string' ? candidate.machineLabel : 'This Mac',
      provider: candidate.provider,
      providerName: typeof candidate.providerName === 'string' ? candidate.providerName : candidate.provider,
      providerTargetId: candidate.providerTargetId,
      accountContext: typeof candidate.accountContext === 'string' ? candidate.accountContext : ''
    };
  }
  return null;
}

function ensureHostSyncGlobal(): void {
  if (typeof window === 'undefined' || window.__assemblyHybridSync) return;
  window.__assemblyHybridSync = (raw: unknown) => {
    if (dispatchOAuthCallbackIfMatched(raw)) return;
    if (dispatchBrowserSyncIfMatched(raw)) return;
    const parsed = parseHybridHostEvent(raw);
    if (!parsed) return;
    for (const listener of hostListeners) {
      listener(parsed);
    }
  };
}

/**
 * Sends a single tagged embedded-browser command to Rust `BrowserHost` and awaits its correlated
 * `browserResponse` frame.
 */
export async function invokeBrowserHostCommand<T>(
  command: Record<string, unknown>,
  signal?: AbortSignal
): Promise<T> {
  if (!hasNativeHostIpc()) {
    throw new NativeBrowserIpcError(
      'unsupported',
      'Embedded browser tabs require the native Assembly desktop window.'
    );
  }
  ensureHostSyncGlobal();
  return await browserRequests.request<T>((requestId) => {
    postHybridIpc({ t: 'browser_command', request_id: requestId, command });
  }, signal);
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

/**
 * Subscribes to native embedded-browser events (`browserNavigation`, `browserElementSelected`,
 * `browserTabClosed`) pushed by Rust `BrowserHost`.
 */
export function subscribeBrowserHostEvents(listener: BrowserHostListener): () => void {
  ensureHostSyncGlobal();
  browserListeners.add(listener);
  return () => {
    browserListeners.delete(listener);
  };
}

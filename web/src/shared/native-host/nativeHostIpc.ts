/**
 * Typed IPC bridge from SvelteKit to Assembly's GPUIKit PassthroughSurface
 * (desktop/src/core/native_views/passthrough_surface.rs::HybridIpcMessage).
 */

import { createPendingRequestBridge } from '../api/socket/socketChannel.ts';
import { getLocalMachineLabel } from '../lib/localMachineLabel.ts';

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

export interface NativeFilesTargetPayload {
  sessionId?: string | null;
  machine?: string | null;
  checkoutRoot?: string | null;
  folderViewId?: string | null;
  readOnlyReason?: string | null;
}

export function setNativeFilesTarget(target: NativeFilesTargetPayload): void {
  postHybridIpc({
    t: 'set_files_target',
    session_id: target.sessionId ?? null,
    machine: target.machine ?? null,
    checkout_root: target.checkoutRoot ?? null,
    folder_view_id: target.folderViewId ?? null,
    read_only_reason: target.readOnlyReason ?? null
  });
}

export function focusNativeFilesFilter(): void {
  postHybridIpc({ t: 'focus_files_filter' });
}

export function refreshNativeFiles(): void {
  postHybridIpc({ t: 'refresh_files' });
}

export function sendNativeFilesCommand(
  action: string,
  path?: string | null,
  destination?: string | null
): void {
  postHybridIpc({
    t: 'files_command',
    action,
    path: path ?? null,
    destination: destination ?? null
  });
}

export function openNativeNewSession(projectId?: string | null, folder?: string | null): void {
  postHybridIpc({
    t: 'new_session',
    project_id: projectId ?? null,
    folder: folder ?? null
  });
}

export function focusNativeWebView(): void {
  postHybridIpc({ t: 'focus_web' });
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

export function notifyProviderSignedIn(): void {
  postHybridIpc({ t: 'provider_signed_in' });
}

export function notifyProvidersChanged(): void {
  postHybridIpc({ t: 'providers_changed' });
}

export function retryRegionBlockedPrompt(sessionId?: string | null): void {
  postHybridIpc({
    t: 'retry_region_blocked_prompt',
    session_id: sessionId ?? null
  });
}

export function notifyProjectCreated(projectId: string, machine: string, title: string): void {
  postHybridIpc({
    t: 'project_created',
    project_id: projectId,
    machine,
    title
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
      sessionId: string | null;
      machine: string | null;
      checkoutRoot: string | null;
      folderViewId: string | null;
      path: string;
      pin: boolean;
      line: number | null;
      column: number | null;
    }
  | {
      type: 'openGitHistory';
      sessionId: string | null;
      machine: string | null;
      checkoutRoot: string | null;
      path: string;
    }
  | {
      type: 'filesContextMenu';
      x: number;
      y: number;
      path: string;
      isDirectory: boolean;
      readOnly: boolean;
      hasClipboard: boolean;
      isLocal: boolean;
      includeExcluded: boolean;
    }
  | {
      type: 'filesSelectedPath';
      path: string | null;
      isDirectory: boolean;
      checkoutRoot: string | null;
    }
  | {
      type: 'filesMutated';
      action: string;
      path: string;
    }
  | {
      type: 'openDiff';
      sessionId: string | null;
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
    }
  | {
      type: 'openNeed';
      machine: string;
      id: string;
    }
  | {
      type: 'openSettings';
      section: string;
    }
  | {
      type: 'chatFocused';
    }
  | {
      type: 'openProviderProxyPrompt';
      sessionId: string;
      machine: string | null;
      machineLabel: string;
      isRemote: boolean;
      provider: string;
    }
  | {
      type: 'openNewProject';
      machine: string | null;
      source: 'composer' | 'command_palette';
    }
  | {
      type: 'openProviderSettings';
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

export function parseHybridHostEvent(raw: unknown): HybridHostEvent | null {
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
      sessionId:
        typeof candidate.sessionId === 'string' && candidate.sessionId.length > 0
          ? candidate.sessionId
          : null,
      machine: typeof candidate.machine === 'string' ? candidate.machine : null,
      checkoutRoot: typeof candidate.checkoutRoot === 'string' ? candidate.checkoutRoot : null,
      folderViewId: typeof candidate.folderViewId === 'string' ? candidate.folderViewId : null,
      path: candidate.path,
      pin: Boolean(candidate.pin),
      line: typeof candidate.line === 'number' ? candidate.line : null,
      column: typeof candidate.column === 'number' ? candidate.column : null
    };
  }
  if (candidate.type === 'openGitHistory' && typeof candidate.path === 'string') {
    return {
      type: 'openGitHistory',
      sessionId: typeof candidate.sessionId === 'string' ? candidate.sessionId : null,
      machine: typeof candidate.machine === 'string' ? candidate.machine : null,
      checkoutRoot: typeof candidate.checkoutRoot === 'string' ? candidate.checkoutRoot : null,
      path: candidate.path
    };
  }
  if (
    candidate.type === 'filesContextMenu' &&
    typeof candidate.x === 'number' &&
    typeof candidate.y === 'number' &&
    typeof candidate.path === 'string'
  ) {
    return {
      type: 'filesContextMenu',
      x: candidate.x,
      y: candidate.y,
      path: candidate.path,
      isDirectory: Boolean(candidate.isDirectory),
      readOnly: Boolean(candidate.readOnly),
      hasClipboard: Boolean(candidate.hasClipboard),
      isLocal: Boolean(candidate.isLocal),
      includeExcluded: candidate.includeExcluded !== false
    };
  }
  if (candidate.type === 'filesSelectedPath') {
    return {
      type: 'filesSelectedPath',
      path: typeof candidate.path === 'string' ? candidate.path : null,
      isDirectory: Boolean(candidate.isDirectory),
      checkoutRoot: typeof candidate.checkoutRoot === 'string' ? candidate.checkoutRoot : null
    };
  }
  if (
    candidate.type === 'filesMutated' &&
    typeof candidate.action === 'string' &&
    typeof candidate.path === 'string'
  ) {
    return {
      type: 'filesMutated',
      action: candidate.action,
      path: candidate.path
    };
  }
  if (candidate.type === 'openDiff' && typeof candidate.path === 'string') {
    return {
      type: 'openDiff',
      sessionId:
        typeof candidate.sessionId === 'string' && candidate.sessionId.length > 0
          ? candidate.sessionId
          : null,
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
      machineLabel:
        typeof candidate.machineLabel === 'string' && candidate.machineLabel.trim()
          ? candidate.machineLabel
          : getLocalMachineLabel(),
      provider: candidate.provider,
      providerName: typeof candidate.providerName === 'string' ? candidate.providerName : candidate.provider,
      providerTargetId: candidate.providerTargetId,
      accountContext: typeof candidate.accountContext === 'string' ? candidate.accountContext : ''
    };
  }
  if (
    candidate.type === 'openNeed' &&
    typeof candidate.machine === 'string' &&
    candidate.machine.length > 0 &&
    typeof candidate.id === 'string' &&
    candidate.id.length > 0
  ) {
    return {
      type: 'openNeed',
      machine: candidate.machine,
      id: candidate.id
    };
  }
  if (
    candidate.type === 'openSettings' &&
    typeof candidate.section === 'string' &&
    candidate.section.trim().length > 0
  ) {
    return {
      type: 'openSettings',
      section: candidate.section.trim()
    };
  }
  if (candidate.type === 'chatFocused') {
    return { type: 'chatFocused' };
  }
  if (
    candidate.type === 'openProviderProxyPrompt' &&
    typeof candidate.sessionId === 'string' &&
    typeof candidate.provider === 'string'
  ) {
    return {
      type: 'openProviderProxyPrompt',
      sessionId: candidate.sessionId,
      machine: typeof candidate.machine === 'string' && candidate.machine.length > 0 ? candidate.machine : null,
      machineLabel:
        typeof candidate.machineLabel === 'string' && candidate.machineLabel.length > 0
          ? candidate.machineLabel
          : getLocalMachineLabel(),
      isRemote: Boolean(candidate.isRemote),
      provider: candidate.provider
    };
  }
  if (candidate.type === 'openNewProject') {
    const source = candidate.source === 'command_palette' ? 'command_palette' : 'composer';
    const machine =
      typeof candidate.machine === 'string' && candidate.machine.trim().length > 0
        ? candidate.machine.trim()
        : null;
    return {
      type: 'openNewProject',
      machine,
      source
    };
  }
  if (candidate.type === 'openProviderSettings') {
    return { type: 'openProviderSettings' };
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

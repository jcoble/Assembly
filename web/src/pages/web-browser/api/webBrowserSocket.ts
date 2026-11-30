/**
 * webBrowserSocket.ts — typed native-host & .NET bulk/engine bridge for the embedded browser panel.
 *
 * All 16 child-WebView commands route to Rust `BrowserHost` over `window.ipc.postMessage`, while
 * annotated viewport captures stream over `.NET`'s `/socket/bulk` (`browser/markup*`) and submit
 * directly to the active GPUIKit Chat session via `browser/sendMarkup`.
 */
import { DEFAULT_BULK_CHUNK_BYTES, runChunkedUpload, socketClient } from '@/shared/api';
import {
  invokeBrowserHostCommand,
  subscribeBrowserHostEvents
} from '@/shared/native-host';
import type {
  BrowserBackend,
  BrowserBackendBoundsInput,
  BrowserBackendNavigationInput,
  BrowserBackendPickerInput,
  BrowserBackendRectInput,
  BrowserBackendTabInput,
  BrowserBackendTabResult,
  BrowserBackendTarget,
  BrowserBackendViewportInput,
  BrowserConversationAttachment,
  BrowserElementMetadata,
  BrowserMarkupCapture,
  BrowserTabNavigationEvent
} from '../model/webBrowserTypes.ts';

interface NativeCaptureResultDto {
  mimeType: string;
  bytesBase64: string;
  width: number;
  height: number;
  sourceHash: string;
}

interface MarkupLeaseDto {
  uploadId: string;
  chunkBytes: number;
}

interface MarkupSavedDto {
  id: string;
  name: string;
  mimeType: string;
  path: string;
}

export type BrowserNavigationSubscriber = (event: BrowserTabNavigationEvent) => void;

const browserNavigationSubscribers = new Set<BrowserNavigationSubscriber>();
let stopNativeNavigationBridge: (() => void) | null = null;

function parseNavigationEvent(raw: Record<string, unknown>): BrowserTabNavigationEvent | null {
  if (
    typeof raw.workspaceId !== 'string' ||
    typeof raw.tabId !== 'string' ||
    typeof raw.generation !== 'number' ||
    typeof raw.url !== 'string' ||
    typeof raw.title !== 'string'
  ) {
    return null;
  }
  return {
    workspaceId: raw.workspaceId,
    tabId: raw.tabId,
    generation: raw.generation,
    url: raw.url,
    title: raw.title,
    canGoBack: Boolean(raw.canGoBack),
    canGoForward: Boolean(raw.canGoForward)
  };
}

function syncNativeNavigationBridge(): void {
  if (browserNavigationSubscribers.size === 0) {
    stopNativeNavigationBridge?.();
    stopNativeNavigationBridge = null;
    return;
  }
  if (stopNativeNavigationBridge) return;
  stopNativeNavigationBridge = subscribeBrowserHostEvents((incoming) => {
    if (incoming.type !== 'browserNavigation') return;
    const parsed = parseNavigationEvent(incoming.event);
    if (!parsed) return;
    for (const subscriber of browserNavigationSubscribers) {
      subscriber(parsed);
    }
  });
}

export function subscribeToBrowserNavigation(
  subscriber: BrowserNavigationSubscriber
): () => void {
  browserNavigationSubscribers.add(subscriber);
  syncNativeNavigationBridge();
  return () => {
    browserNavigationSubscribers.delete(subscriber);
    syncNativeNavigationBridge();
  };
}

export function emitBrowserNavigationForTest(event: BrowserTabNavigationEvent): void {
  for (const subscriber of browserNavigationSubscribers) {
    subscriber(event);
  }
}

function base64ToBytes(encoded: string): number[] {
  const binary = atob(encoded);
  const bytes = new Array<number>(binary.length);
  for (let i = 0; i < binary.length; i += 1) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

export async function saveBrowserMarkupAttachment(input: {
  ownedId: string;
  name: string;
  mimeType: string;
  bytes: readonly number[];
}): Promise<BrowserConversationAttachment> {
  const payload = Uint8Array.from(input.bytes);
  const lease = await socketClient.call<MarkupLeaseDto>(
    'browser',
    'markupBegin',
    {
      session: input.ownedId,
      mimeType: input.mimeType || 'image/png',
      size: payload.byteLength,
      name: input.name || 'browser-markup.png'
    },
    { channel: 'bulk' }
  );
  const chunkBytes = lease.chunkBytes > 0 ? lease.chunkBytes : DEFAULT_BULK_CHUNK_BYTES;
  const saved = await runChunkedUpload<MarkupSavedDto>(payload, {
    chunkBytes,
    begin: async () => lease.uploadId,
    sendChunk: async (uploadId, offset, data) => {
      await socketClient.call(
        'browser',
        'markupChunk',
        { uploadId, offset, data },
        { channel: 'bulk' }
      );
    },
    commit: async (uploadId) =>
      await socketClient.call<MarkupSavedDto>(
        'browser',
        'markupCommit',
        { uploadId },
        { channel: 'bulk' }
      ),
    drop: async (uploadId) => {
      await socketClient.call('browser', 'markupDrop', { uploadId }, { channel: 'bulk' });
    }
  });
  return {
    id: saved.id,
    name: saved.name,
    mimeType: saved.mimeType,
    path: saved.path,
    previewUrl: ''
  };
}

export async function sendBrowserMarkupToChat(input: {
  ownedId: string;
  text: string;
  file: File;
}): Promise<void> {
  const buffer = await input.file.arrayBuffer();
  const saved = await saveBrowserMarkupAttachment({
    ownedId: input.ownedId,
    name: input.file.name || 'browser-markup.png',
    mimeType: input.file.type || 'image/png',
    bytes: Array.from(new Uint8Array(buffer))
  });
  await socketClient.call('browser', 'sendMarkup', {
    session: input.ownedId,
    text: input.text,
    attachmentPath: saved.path,
    attachmentName: saved.name
  });
}

export class SocketBrowserBackend implements BrowserBackend {
  async create_browser_tab(input: BrowserBackendTabInput): Promise<BrowserBackendTabResult> {
    return await invokeBrowserHostCommand<BrowserBackendTabResult>({ op: 'createTab', input });
  }

  async set_browser_tab_bounds(input: BrowserBackendBoundsInput): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'setTabBounds', input });
  }

  async set_browser_tab_viewport(input: BrowserBackendViewportInput): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'setTabViewport', input });
  }

  async show_browser_tab(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'showTab', input });
  }

  async hide_browser_workspace(input: { workspaceId: string }): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'hideWorkspace', input });
  }

  async navigate_browser_tab(input: BrowserBackendNavigationInput): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'navigateTab', input });
  }

  async reload_browser_tab(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'reloadTab', input });
  }

  async go_back_browser_tab(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'goBack', input });
  }

  async go_forward_browser_tab(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'goForward', input });
  }

  async close_browser_tab(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'closeTab', input });
  }

  async arm_browser_element_picker(input: BrowserBackendPickerInput): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'armElementPicker', input });
  }

  async cancel_browser_element_picker(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'cancelElementPicker', input });
  }

  async inspect_browser_rect(
    input: BrowserBackendRectInput
  ): Promise<BrowserElementMetadata | null> {
    return await invokeBrowserHostCommand<BrowserElementMetadata | null>({
      op: 'inspectRect',
      input
    });
  }

  async capture_browser_viewport(input: BrowserBackendTarget): Promise<BrowserMarkupCapture> {
    const raw = await invokeBrowserHostCommand<NativeCaptureResultDto>({
      op: 'captureViewport',
      input
    });
    return {
      mimeType: raw.mimeType || 'image/png',
      bytes: base64ToBytes(raw.bytesBase64),
      width: raw.width,
      height: raw.height,
      sourceHash: raw.sourceHash
    };
  }

  async open_browser_tab_devtools(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'openDevtools', input });
  }

  async open_browser_tab_external(input: BrowserBackendTarget): Promise<void> {
    await invokeBrowserHostCommand<null>({ op: 'openExternal', input });
  }
}

export function createBrowserBackend(): BrowserBackend {
  return new SocketBrowserBackend();
}

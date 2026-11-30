/**
 * webBrowserSocket.ts — typed backend boundary for the embedded browser panel.
 *
 * Embedded native child-webview commands and chat-attachment staging are not
 * wired in the .NET backend yet; each method surfaces a typed `backendGap()`
 * while keeping 100% of the 1:1 browser toolbar, annotation canvas, and
 * mini-composer controls intact.
 */
import { backendGap } from '@/shared/api';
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

export type BrowserNavigationSubscriber = (event: BrowserTabNavigationEvent) => void;

const browserNavigationSubscribers = new Set<BrowserNavigationSubscriber>();

export function subscribeToBrowserNavigation(
  subscriber: BrowserNavigationSubscriber
): () => void {
  browserNavigationSubscribers.add(subscriber);
  return () => {
    browserNavigationSubscribers.delete(subscriber);
  };
}

export function emitBrowserNavigationForTest(event: BrowserTabNavigationEvent): void {
  for (const subscriber of browserNavigationSubscribers) {
    subscriber(event);
  }
}

export async function saveBrowserMarkupAttachment(_input: {
  ownedId: string;
  name: string;
  mimeType: string;
  bytes: readonly number[];
}): Promise<BrowserConversationAttachment> {
  return backendGap('web-browser', 'saveMarkupAttachment', 'shell/browser/browserStore.svelte.ts');
}

export async function sendBrowserMarkupToChat(_input: {
  ownedId: string;
  text: string;
  file: File;
}): Promise<void> {
  return backendGap('web-browser', 'sendMarkupToChat', 'shell/browser/components/BrowserPanel.svelte');
}

export class SocketBrowserBackend implements BrowserBackend {
  async create_browser_tab(_input: BrowserBackendTabInput): Promise<BrowserBackendTabResult> {
    return backendGap('web-browser', 'createTab', 'shell/browser/browserBackend.ts');
  }

  async set_browser_tab_bounds(_input: BrowserBackendBoundsInput): Promise<void> {
    return backendGap('web-browser', 'setTabBounds', 'shell/browser/browserBackend.ts');
  }

  async set_browser_tab_viewport(_input: BrowserBackendViewportInput): Promise<void> {
    return backendGap('web-browser', 'setTabViewport', 'shell/browser/browserBackend.ts');
  }

  async show_browser_tab(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'showTab', 'shell/browser/browserBackend.ts');
  }

  async hide_browser_workspace(_input: { workspaceId: string }): Promise<void> {
    return backendGap('web-browser', 'hideWorkspace', 'shell/browser/browserBackend.ts');
  }

  async navigate_browser_tab(_input: BrowserBackendNavigationInput): Promise<void> {
    return backendGap('web-browser', 'navigateTab', 'shell/browser/browserBackend.ts');
  }

  async reload_browser_tab(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'reloadTab', 'shell/browser/browserBackend.ts');
  }

  async go_back_browser_tab(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'goBack', 'shell/browser/browserBackend.ts');
  }

  async go_forward_browser_tab(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'goForward', 'shell/browser/browserBackend.ts');
  }

  async close_browser_tab(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'closeTab', 'shell/browser/browserBackend.ts');
  }

  async arm_browser_element_picker(_input: BrowserBackendPickerInput): Promise<void> {
    return backendGap('web-browser', 'armElementPicker', 'shell/browser/browserBackend.ts');
  }

  async cancel_browser_element_picker(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'cancelElementPicker', 'shell/browser/browserBackend.ts');
  }

  async inspect_browser_rect(
    _input: BrowserBackendRectInput
  ): Promise<BrowserElementMetadata | null> {
    return backendGap('web-browser', 'inspectRect', 'shell/browser/browserBackend.ts');
  }

  async capture_browser_viewport(_input: BrowserBackendTarget): Promise<BrowserMarkupCapture> {
    return backendGap('web-browser', 'captureViewport', 'shell/browser/browserBackend.ts');
  }

  async open_browser_tab_devtools(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'openDevtools', 'shell/browser/browserBackend.ts');
  }

  async open_browser_tab_external(_input: BrowserBackendTarget): Promise<void> {
    return backendGap('web-browser', 'openExternal', 'shell/browser/browserBackend.ts');
  }
}

export function createBrowserBackend(): BrowserBackend {
  return new SocketBrowserBackend();
}

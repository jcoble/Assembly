/**
 * webBrowserStore.svelte.ts — reactive workspace state for the embedded browser page.
 */
import {
  createBrowserBackend,
  saveBrowserMarkupAttachment
} from '../api/webBrowserSocket.ts';
import { normalizeBrowserUrl } from '../lib/normalizeBrowserUrl.ts';
import {
  activateBrowserWorkspace,
  BrowserModelError,
  captureBrowserMarkup,
  captureBrowserWorkspace,
  closeBrowserTab,
  createBrowserTab,
  deactivateBrowserWorkspace as deactivateBrowserWorkspaceModel,
  navigateActiveBrowserTab,
  selectBrowserTab,
  setBrowserPresentationMode,
  setBrowserViewport,
  stageBrowserFeedbackPreview,
  type BrowserCaptureOptions,
  type BrowserFeedbackStageOptions
} from './webBrowserModel.ts';
import {
  createBrowserWorkspace,
  type BrowserBackend,
  type BrowserConversationBridge,
  type BrowserFeedbackPreview,
  type BrowserMarkupCapture,
  type BrowserModelContext,
  type BrowserPresentationMode,
  type BrowserTabNavigationEvent,
  type BrowserViewportPreset,
  type BrowserWorkspaceState,
  type SessionBrowserTabWorkspace,
  type SessionBrowserWorkspace
} from './webBrowserTypes.ts';

export const INVALID_URL_MESSAGE = 'Enter an http, https, or file address';

export interface BrowserCompatibilityState {
  url: string;
  inputUrl: string;
  frameKey: number;
  error: string;
  activated: boolean;
  workspace: BrowserWorkspaceState;
  backend: BrowserBackend;
}

const workspace = createBrowserWorkspace({ workspaceId: 'next-browser' });
workspace.lastGeneration = Date.now();
const backend = createBrowserBackend();

const restored = $state<{ tabs: SessionBrowserTabWorkspace[]; activeTabId: string | null }>({
  tabs: [],
  activeTabId: null
});

const conversationBridge: BrowserConversationBridge = {
  read() {
    return null;
  },
  async saveAttachment(input) {
    return await saveBrowserMarkupAttachment(input);
  }
};

export const browser = $state<BrowserCompatibilityState>({
  url: '',
  inputUrl: '',
  frameKey: 0,
  error: '',
  activated: false,
  workspace,
  backend
});

export const browserWorkspace = browser.workspace;
export const browserBackend = browser.backend;

function modelContext(): BrowserModelContext {
  return { workspace: browser.workspace, backend: browser.backend };
}

function syncLegacy(nextUrl?: string, bumpFrame = false): void {
  const active = browser.workspace.activeTabId
    ? browser.workspace.tabs[browser.workspace.activeTabId] ?? null
    : null;
  const url = nextUrl ?? active?.url ?? '';
  if (bumpFrame) browser.frameKey += 1;
  browser.url = url;
  browser.inputUrl = active?.inputUrl ?? url;
  browser.activated = browser.workspace.activated;
  browser.error = browser.workspace.error ?? '';
}

export function captureBrowserState(): SessionBrowserWorkspace {
  const tabs = browser.workspace.tabOrder
    .map((id) => browser.workspace.tabs[id])
    .filter((tab) => Boolean(tab))
    .map((tab) => ({
      id: tab.id,
      url: tab.url,
      inputUrl: tab.inputUrl,
      title: tab.title
    }));
  return {
    tabs: tabs.length > 0 ? tabs : restored.tabs.map((tab) => ({ ...tab })),
    activeTabId: browser.workspace.activeTabId ?? restored.activeTabId
  };
}

export function restoreBrowserState(snapshot: SessionBrowserWorkspace | null | undefined): void {
  restored.tabs = snapshot?.tabs.map((tab) => ({ ...tab })) ?? [];
  restored.activeTabId = snapshot?.activeTabId ?? restored.tabs.at(-1)?.id ?? null;
  const restoredActive = restored.tabs.find((tab) => tab.id === restored.activeTabId) ?? null;
  browser.workspace.activated = false;
  browser.workspace.error = null;
  browser.url = restoredActive?.url ?? '';
  browser.inputUrl = restoredActive?.inputUrl ?? browser.url;
  browser.activated = false;
  browser.error = '';
}

export function activateBrowser(): void {
  if (browser.workspace.activated) return;
  const savedUrl = normalizeBrowserUrl(browser.url);
  try {
    activateBrowserWorkspace(modelContext());
    if (restored.tabs.length > 0 && !browser.workspace.activeTabId) {
      for (const remembered of restored.tabs) {
        createBrowserTab(modelContext(), {
          tabId: remembered.id,
          url: remembered.url,
          title: remembered.title
        });
        const created = browser.workspace.tabs[remembered.id];
        if (created) created.inputUrl = remembered.inputUrl;
      }
      if (restored.activeTabId && browser.workspace.tabs[restored.activeTabId]) {
        selectBrowserTab(modelContext(), restored.activeTabId);
      }
      restored.tabs = [];
      restored.activeTabId = null;
    } else if (savedUrl && !browser.workspace.activeTabId) {
      createBrowserTab(modelContext(), { url: savedUrl });
    }
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
    syncLegacy();
  }
}

export function deactivateBrowserWorkspace(): void {
  try {
    deactivateBrowserWorkspaceModel(modelContext());
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
    syncLegacy();
  }
}

export function releaseBrowserWorkspace(): void {
  const url = browser.url;
  const inputUrl = browser.inputUrl;
  const liveTabs = browser.workspace.tabOrder
    .map((id) => browser.workspace.tabs[id])
    .filter((tab) => Boolean(tab))
    .map((tab) => ({
      id: tab.id,
      url: tab.url,
      inputUrl: tab.inputUrl,
      title: tab.title
    }));
  if (liveTabs.length > 0) {
    restored.tabs = liveTabs;
    restored.activeTabId = browser.workspace.activeTabId;
  }
  deactivateBrowserWorkspaceModel(modelContext());
  for (const tabId of Object.keys(browser.workspace.tabs)) {
    closeBrowserTab(modelContext(), tabId);
  }
  browser.workspace.tabs = {};
  browser.workspace.tabOrder = [];
  browser.workspace.activeTabId = null;
  browser.workspace.activated = false;
  browser.workspace.interaction = 'browse';
  browser.workspace.pendingSelection = null;
  browser.workspace.pendingSelectionKind = null;
  browser.workspace.pendingMarkup = null;
  browser.workspace.queue = [];
  browser.workspace.markupCaptures = {};
  browser.workspace.error = null;
  browser.url = url;
  browser.inputUrl = inputUrl;
  browser.activated = false;
  browser.error = '';
}

export function hasRestoredBrowserTabs(tabId?: string): boolean {
  if (tabId) return restored.tabs.some((tab) => tab.id === tabId);
  return restored.tabs.length > 0;
}

export function queueBrowserPageTab(url = ''): string {
  const id = `tab-${crypto.randomUUID()}`;
  restored.tabs = [...restored.tabs, { id, url, inputUrl: url, title: 'New browser tab' }];
  restored.activeTabId = id;
  return id;
}

export function selectBrowserPageTab(id: string): void {
  if (browser.workspace.tabs[id]) {
    activateBrowser();
    syncBrowserTab(id);
  } else if (restored.tabs.some((tab) => tab.id === id)) {
    restored.activeTabId = id;
    const target = restored.tabs.find((tab) => tab.id === id) ?? null;
    browser.url = target?.url ?? '';
    browser.inputUrl = target?.inputUrl ?? browser.url;
  } else {
    if (browser.workspace.activated) deactivateBrowserWorkspace();
    browser.workspace.activeTabId = null;
    browser.url = '';
    browser.inputUrl = '';
    browser.error = '';
  }
}

export function setBrowserUrl(value: string, preferredTabId?: string): boolean {
  try {
    activateBrowser();
    const targetId = preferredTabId?.trim() || undefined;
    const active = browser.workspace.activeTabId
      ? browser.workspace.tabs[browser.workspace.activeTabId] ?? null
      : null;
    if (targetId && active?.id !== targetId) {
      if (browser.workspace.tabs[targetId]) {
        selectBrowserTab(modelContext(), targetId);
        navigateActiveBrowserTab(modelContext(), value);
      } else {
        createBrowserTab(modelContext(), { tabId: targetId, url: value });
      }
    } else if (!active) {
      createBrowserTab(modelContext(), { tabId: targetId, url: value });
    } else {
      navigateActiveBrowserTab(modelContext(), value);
    }
    browser.workspace.error = null;
    syncLegacy(undefined, true);
    return true;
  } catch (error) {
    browser.error = error instanceof BrowserModelError ? error.message : INVALID_URL_MESSAGE;
    browser.workspace.error = browser.error;
    return false;
  }
}

export function openBrowserUrl(url: string): boolean {
  return setBrowserUrl(url);
}

export async function reloadBrowserFrame(): Promise<void> {
  const active = browser.workspace.activeTabId
    ? browser.workspace.tabs[browser.workspace.activeTabId] ?? null
    : null;
  if (!active) return;
  try {
    await browser.backend.reload_browser_tab({
      workspaceId: active.workspaceId,
      tabId: active.id,
      generation: active.generation
    });
    browser.frameKey += 1;
    browser.workspace.error = null;
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
  }
  syncLegacy();
}

export function clearBrowserUrl(): void {
  const active = browser.workspace.activeTabId
    ? browser.workspace.tabs[browser.workspace.activeTabId] ?? null
    : null;
  if (active) closeBrowserTab(modelContext(), active.id);
  browser.workspace.error = null;
  browser.url = '';
  browser.inputUrl = '';
  browser.activated = browser.workspace.activated;
}

export function clearBrowserError(): void {
  browser.error = '';
  browser.workspace.error = null;
}

export function createBrowserPageTab(): string | null {
  try {
    activateBrowser();
    const tab = createBrowserTab(modelContext());
    syncLegacy();
    return tab.id;
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
    syncLegacy();
    return null;
  }
}

export function closeBrowserPageTab(tabId: string): void {
  restored.tabs = restored.tabs.filter((tab) => tab.id !== tabId);
  if (restored.activeTabId === tabId) restored.activeTabId = restored.tabs.at(-1)?.id ?? null;
  try {
    closeBrowserTab(modelContext(), tabId);
    if (browser.workspace.activeTabId) {
      selectBrowserTab(modelContext(), browser.workspace.activeTabId);
    }
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
    syncLegacy();
  }
}

export function setBrowserPresentation(mode: BrowserPresentationMode): void {
  try {
    setBrowserPresentationMode(modelContext(), mode);
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
    syncLegacy();
  }
}

export function setBrowserViewportPreset(value: BrowserViewportPreset): void {
  try {
    setBrowserViewport(modelContext(), value);
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
  }
}

export function captureBrowserView(): ReturnType<typeof captureBrowserWorkspace> {
  return captureBrowserWorkspace(modelContext());
}

export async function captureBrowserMarkupView(
  options?: Omit<BrowserCaptureOptions, 'forMarkup'>
): Promise<BrowserMarkupCapture> {
  return await captureBrowserMarkup(modelContext(), options);
}

export function stageBrowserFeedback(options?: BrowserFeedbackStageOptions): BrowserFeedbackPreview {
  return stageBrowserFeedbackPreview(browserModelContext(options?.bridge), options);
}

export function browserModelContext(conversation?: BrowserConversationBridge): BrowserModelContext {
  return { ...modelContext(), conversation: conversation ?? conversationBridge };
}

export function syncBrowserTab(tabId: string): void {
  try {
    selectBrowserTab(modelContext(), tabId);
    syncLegacy();
  } catch (error) {
    browser.workspace.error = error instanceof Error ? error.message : String(error);
  }
}

export function syncBrowserNavigation(event: BrowserTabNavigationEvent): void {
  const tab = browser.workspace.tabs[event.tabId];
  if (
    !tab ||
    event.workspaceId !== browser.workspace.workspaceId ||
    event.generation !== tab.generation
  ) {
    return;
  }
  tab.url = event.url;
  tab.inputUrl = event.url;
  tab.title = event.title;
  tab.canGoBack = event.canGoBack;
  tab.canGoForward = event.canGoForward;
  tab.loadState = 'loaded';
  syncLegacy();
}

import { createInMemoryBrowserBackend } from '../api/webBrowserInMemoryBackend.ts';
import { resolveBrowserViewport } from './webBrowserBounds.ts';
import {
  BrowserModelError,
  captureBrowserMarkupFromContext,
  captureBrowserWorkspaceFromContext,
  describeBrowserError,
  formatBrowserFeedback,
  stageBrowserFeedbackPreviewFromContext,
  type BrowserCaptureOptions,
  type BrowserFeedbackStageOptions
} from './webBrowserFeedbackStaging.ts';
import {
  acceptBrowserElementSelection,
  beginBrowserElementPicker,
  cancelBrowserAnnotation,
  collapseBrowserToControl,
  expandBrowserFrom,
  minimizeBrowserToPrevious,
  queueBrowserAnnotation,
  removeBrowserAnnotation,
  restoreBrowserToDock,
  setBrowserPresentationMode,
  type BrowserPresentationOptions
} from './webBrowserModelActions.ts';
import {
  activeTab,
  backendTarget,
  bumpIdSequenceFromTabId,
  callBackend,
  contextFor,
  ensureSafeBrowserUrl,
  idFor,
  isBackend,
  isContext,
  isCurrentBackendTarget,
  isCurrentBrowserWorkspace,
  isWorkspace,
  localFileTitle,
  parseWorkspaceAndInput,
  setWorkspaceError,
  updateActiveGeneration
} from './webBrowserModelContext.ts';
import { isExpandedBrowserMode } from './webBrowserPresentation.ts';
import {
  createBrowserWorkspace,
  type BrowserAnnotationInput,
  type BrowserBackend,
  type BrowserConversationBridge,
  type BrowserElementSelectionInput,
  type BrowserFeedbackAttachment,
  type BrowserFeedbackPreview,
  type BrowserMarkupCapture,
  type BrowserMarkupInput,
  type BrowserModelContext,
  type BrowserPresentationMode,
  type BrowserTabState,
  type BrowserViewport,
  type BrowserViewportPreset,
  type BrowserWorkspaceCapture,
  type BrowserWorkspaceState
} from './webBrowserTypes.ts';

export {
  acceptBrowserElementSelection,
  beginBrowserElementPicker,
  BrowserModelError,
  cancelBrowserAnnotation,
  collapseBrowserToControl,
  describeBrowserError,
  expandBrowserFrom,
  formatBrowserFeedback,
  minimizeBrowserToPrevious,
  queueBrowserAnnotation,
  removeBrowserAnnotation,
  restoreBrowserToDock,
  setBrowserPresentationMode,
  type BrowserCaptureOptions,
  type BrowserFeedbackStageOptions,
  type BrowserPresentationOptions
};

export interface CreateBrowserTabInput {
  tabId?: string;
  url?: string;
  title?: string;
  viewport?:
    | BrowserViewport
    | BrowserViewportPreset
    | { preset?: string; width?: number | null; height?: number | null };
  generation?: number;
}

export interface ActivateBrowserWorkspaceInput {
  workspaceId?: string;
  ownedId?: string | null;
  initialUrl?: string;
  profileSummary?: { id: string; label: string } | null;
}

export interface BrowserModelHandle {
  readonly workspace: BrowserWorkspaceState;
  readonly backend: BrowserBackend;
  activateBrowserWorkspace(input?: ActivateBrowserWorkspaceInput): BrowserWorkspaceState;
  deactivateBrowserWorkspace(): BrowserWorkspaceState;
  createBrowserTab(input?: CreateBrowserTabInput): BrowserTabState;
  selectBrowserTab(tabId: string): BrowserWorkspaceState;
  closeBrowserTab(tabId: string): BrowserWorkspaceState;
  navigateActiveBrowserTab(url: string): BrowserTabState | null;
  setBrowserViewport(viewport: CreateBrowserTabInput['viewport']): BrowserTabState | null;
  setBrowserPresentationMode(
    mode: BrowserPresentationMode,
    options?: BrowserPresentationOptions
  ): BrowserWorkspaceState;
  expandBrowserFrom(mode?: BrowserPresentationMode): BrowserWorkspaceState;
  restoreBrowserToDock(): BrowserWorkspaceState;
  minimizeBrowserToPrevious(): BrowserWorkspaceState;
  collapseBrowserToControl(): BrowserWorkspaceState;
  beginBrowserElementPicker(kind?: 'grab' | 'annotation'): BrowserWorkspaceState;
  acceptBrowserElementSelection(input: BrowserElementSelectionInput): BrowserWorkspaceState;
  cancelBrowserAnnotation(): BrowserWorkspaceState;
  queueBrowserAnnotation(
    input?: BrowserAnnotationInput | BrowserMarkupInput
  ): BrowserFeedbackAttachment | null;
  removeBrowserAnnotation(id: string): BrowserWorkspaceState;
  captureBrowserWorkspace(): BrowserWorkspaceCapture;
  captureBrowserMarkup(
    options?: Omit<BrowserCaptureOptions, 'forMarkup'>
  ): Promise<BrowserMarkupCapture>;
  formatBrowserFeedback(attachment: BrowserFeedbackAttachment): string;
  stageBrowserFeedbackPreview(options?: BrowserFeedbackStageOptions): BrowserFeedbackPreview;
}

export function activateBrowserWorkspace(
  first?: BrowserWorkspaceState | BrowserModelContext | ActivateBrowserWorkspaceInput,
  second?: BrowserModelContext | BrowserBackend | ActivateBrowserWorkspaceInput
): BrowserWorkspaceState {
  let context: BrowserModelContext;
  let input: ActivateBrowserWorkspaceInput;
  if (isContext(first)) {
    context = first;
    input =
      second && !isContext(second) && !isBackend(second)
        ? (second as ActivateBrowserWorkspaceInput)
        : {};
  } else if (isWorkspace(first)) {
    context = contextFor(first, second);
    input = {};
  } else {
    context = isContext(second) || isBackend(second) ? contextFor(second) : contextFor();
    input = first ?? {};
  }
  const workspace = context.workspace;
  if (input.workspaceId?.trim() && Object.keys(workspace.tabs).length === 0) {
    workspace.workspaceId = input.workspaceId.trim();
  }
  if (input.ownedId !== undefined) workspace.ownedId = input.ownedId?.trim() || null;
  if (input.profileSummary !== undefined) {
    workspace.profileSummary = input.profileSummary ? { ...input.profileSummary } : null;
  }
  if (!workspace.activated && workspace.presentation === 'maximized') {
    workspace.presentation = 'docked';
    workspace.previousPresentation = null;
  }
  workspace.activated = true;
  workspace.error = null;
  if (input.initialUrl?.trim() && !workspace.activeTabId) {
    createBrowserTab(context, { url: input.initialUrl });
  }
  const tab = activeTab(context);
  if (tab) {
    const target = backendTarget(tab);
    callBackend(
      context,
      () => context.backend!.show_browser_tab(target),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, target)
    );
  }
  return workspace;
}

export function deactivateBrowserWorkspace(
  target?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceState {
  const context = contextFor(target);
  const workspaceId = context.workspace.workspaceId;
  callBackend(
    context,
    () => context.backend!.hide_browser_workspace({ workspaceId }),
    (error) => setWorkspaceError(context, error),
    () => isCurrentBrowserWorkspace(context, workspaceId)
  );
  context.workspace.activated = false;
  context.workspace.interaction = 'browse';
  context.workspace.pendingSelection = null;
  context.workspace.pendingMarkup = null;
  return context.workspace;
}

export function createBrowserTab(
  first?: string | BrowserWorkspaceState | BrowserModelContext | CreateBrowserTabInput,
  second?: CreateBrowserTabInput | BrowserBackend
): BrowserTabState {
  const parsed = parseWorkspaceAndInput<CreateBrowserTabInput>(first, second, {});
  const context = parsed.context;
  const input = typeof first === 'string' ? { url: first } : parsed.input;
  const workspace = context.workspace;
  const tabId = input.tabId?.trim() || idFor(context, 'tab');
  bumpIdSequenceFromTabId(tabId);
  const existing = workspace.tabs[tabId];
  if (existing) {
    workspace.activeTabId = existing.id;
    workspace.activated = true;
    return existing;
  }
  const url = input.url?.trim() ? ensureSafeBrowserUrl(input.url) : '';
  const viewportInput = input.viewport;
  const viewport: BrowserViewport =
    typeof viewportInput === 'object' && viewportInput !== null && 'preset' in viewportInput
      ? resolveBrowserViewport(
          viewportInput as { preset?: string; width?: number | null; height?: number | null }
        )
      : resolveBrowserViewport((viewportInput as BrowserViewportPreset | undefined) ?? 'responsive');
  const generation = Math.max(workspace.lastGeneration + 1, input.generation ?? 1);
  const tab: BrowserTabState = {
    id: tabId,
    workspaceId: workspace.workspaceId,
    url,
    inputUrl: url,
    title: input.title?.trim() || (url ? new URL(url).hostname : 'New browser tab'),
    loadState: url ? 'loading' : 'idle',
    canGoBack: false,
    canGoForward: false,
    viewport,
    annotations: [],
    generation,
    error: null
  };
  workspace.tabs[tabId] = tab;
  workspace.tabOrder = [...workspace.tabOrder, tabId];
  workspace.activeTabId = tabId;
  workspace.activeGeneration = generation;
  workspace.lastGeneration = generation;
  workspace.activated = true;
  workspace.error = null;
  const target = backendTarget(tab);
  callBackend(
    context,
    () =>
      context.backend!.create_browser_tab({
        ...target,
        url,
        bounds: workspace.floatingBounds,
        viewport,
        profileId: workspace.profileSummary?.id ?? null
      }),
    (error) => {
      tab.error = describeBrowserError(error);
      tab.loadState = 'error';
      setWorkspaceError(context, error);
    },
    () => isCurrentBackendTarget(context, target)
  );
  return tab;
}

export function selectBrowserTab(
  first: string | BrowserWorkspaceState | BrowserModelContext,
  second?: string | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const tabId = typeof first === 'string' ? first : typeof second === 'string' ? second : '';
  if (!tabId || !context.workspace.tabs[tabId]) {
    throw new BrowserModelError('That browser tab is no longer available');
  }
  context.workspace.activeTabId = tabId;
  updateActiveGeneration(context, context.workspace.tabs[tabId]);
  context.workspace.error = null;
  const tab = context.workspace.tabs[tabId];
  if (context.workspace.activated && isExpandedBrowserMode(context.workspace.presentation)) {
    const target = backendTarget(tab);
    callBackend(
      context,
      () => context.backend!.show_browser_tab(target),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, target)
    );
  }
  return context.workspace;
}

export function closeBrowserTab(
  first: string | BrowserWorkspaceState | BrowserModelContext,
  second?: string | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const tabId = typeof first === 'string' ? first : typeof second === 'string' ? second : '';
  const tab = context.workspace.tabs[tabId];
  if (!tab) return context.workspace;
  const target = backendTarget(tab);
  callBackend(
    context,
    () => context.backend!.close_browser_tab(target),
    (error) => setWorkspaceError(context, error),
    () => isCurrentBackendTarget(context, target)
  );
  delete context.workspace.tabs[tabId];
  context.workspace.tabOrder = context.workspace.tabOrder.filter((id) => id !== tabId);
  if (context.workspace.activeTabId === tabId) {
    const nextId =
      context.workspace.tabOrder[Math.max(0, context.workspace.tabOrder.length - 1)] ?? null;
    context.workspace.activeTabId = nextId;
  }
  updateActiveGeneration(context, activeTab(context));
  if (!context.workspace.activeTabId) context.workspace.interaction = 'browse';
  return context.workspace;
}

export function navigateActiveBrowserTab(
  first: string | BrowserWorkspaceState | BrowserModelContext,
  second?: string | BrowserModelContext
): BrowserTabState | null {
  const context =
    typeof first === 'string' && (isWorkspace(second) || isContext(second))
      ? contextFor(second)
      : contextFor(isWorkspace(first) || isContext(first) ? first : undefined);
  const url = typeof first === 'string' ? first : typeof second === 'string' ? second : '';
  const tab = activeTab(context);
  if (!tab) return null;
  const normalized = ensureSafeBrowserUrl(url);
  const generation = tab.generation + 1;
  tab.url = normalized;
  tab.inputUrl = normalized;
  const parsed = new URL(normalized);
  tab.title = parsed.protocol === 'file:' ? localFileTitle(parsed) : parsed.hostname;
  tab.generation = generation;
  tab.loadState = 'loading';
  tab.error = null;
  tab.canGoBack = true;
  tab.canGoForward = false;
  context.workspace.activeGeneration = generation;
  context.workspace.lastGeneration = Math.max(context.workspace.lastGeneration, generation);
  context.workspace.error = null;
  const target = backendTarget(tab);
  callBackend(
    context,
    () => context.backend!.navigate_browser_tab({ ...target, url: normalized }),
    (error) => {
      tab.error = describeBrowserError(error);
      tab.loadState = 'error';
      setWorkspaceError(context, error);
    },
    () => isCurrentBackendTarget(context, target)
  );
  return tab;
}

export function setBrowserViewport(
  first:
    | BrowserViewport
    | BrowserViewportPreset
    | { preset?: string; width?: number | null; height?: number | null }
    | BrowserWorkspaceState
    | BrowserModelContext,
  second?:
    | BrowserViewport
    | BrowserViewportPreset
    | { preset?: string; width?: number | null; height?: number | null }
    | BrowserModelContext
): BrowserTabState | null {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const input = (isWorkspace(first) || isContext(first) ? second : first) as
    | BrowserViewport
    | BrowserViewportPreset
    | { preset?: string; width?: number | null; height?: number | null };
  const tab = activeTab(context);
  if (!tab) return null;
  const viewport =
    typeof input === 'object' && input !== null && 'preset' in input
      ? resolveBrowserViewport(input)
      : resolveBrowserViewport((input as BrowserViewportPreset | undefined) ?? 'responsive');
  tab.viewport = viewport;
  const method = context.backend?.set_browser_tab_viewport;
  if (method) {
    const target = backendTarget(tab);
    callBackend(
      context,
      () => method.call(context.backend, { ...target, viewport }),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, target)
    );
  }
  return tab;
}

export function captureBrowserWorkspace(
  first?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceCapture {
  return captureBrowserWorkspaceFromContext(contextFor(first));
}

export async function captureBrowserMarkup(
  first?: BrowserWorkspaceState | BrowserModelContext | Omit<BrowserCaptureOptions, 'forMarkup'>,
  second?: Omit<BrowserCaptureOptions, 'forMarkup'>
): Promise<BrowserMarkupCapture> {
  const optionsFromFirst = first && !isWorkspace(first) && !isContext(first) ? first : undefined;
  const context = contextFor(optionsFromFirst ? undefined : first);
  return await captureBrowserMarkupFromContext(context, second ?? optionsFromFirst ?? {});
}

export function stageBrowserFeedbackPreview(
  first?: BrowserWorkspaceState | BrowserModelContext | BrowserFeedbackStageOptions,
  second?: BrowserFeedbackStageOptions | BrowserModelContext
): BrowserFeedbackPreview {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor();
  const options = (isWorkspace(first) || isContext(first) ? second : first) as
    | BrowserFeedbackStageOptions
    | undefined;
  return stageBrowserFeedbackPreviewFromContext(context, options);
}

export function createBrowserModel(input: {
  workspace?: BrowserWorkspaceState;
  backend?: BrowserBackend;
  conversation?: BrowserConversationBridge;
  now?: () => string;
  createId?: BrowserModelContext['createId'];
} = {}): BrowserModelHandle {
  const modelBackend = input.backend ?? createInMemoryBrowserBackend();
  const context: BrowserModelContext = {
    workspace: input.workspace ?? createBrowserWorkspace(),
    backend: modelBackend,
    conversation: input.conversation,
    now: input.now ?? (() => new Date().toISOString()),
    createId: input.createId
  };
  return {
    workspace: context.workspace,
    backend: context.backend!,
    activateBrowserWorkspace: (value) => activateBrowserWorkspace(context, value),
    deactivateBrowserWorkspace: () => deactivateBrowserWorkspace(context),
    createBrowserTab: (value) => createBrowserTab(context, value),
    selectBrowserTab: (tabId) => selectBrowserTab(context, tabId),
    closeBrowserTab: (tabId) => closeBrowserTab(context, tabId),
    navigateActiveBrowserTab: (url) => navigateActiveBrowserTab(context, url),
    setBrowserViewport: (viewport) => setBrowserViewport(context, viewport),
    setBrowserPresentationMode: (mode, options) =>
      setBrowserPresentationMode(context, mode, options),
    expandBrowserFrom: (mode) => expandBrowserFrom(context, mode),
    restoreBrowserToDock: () => restoreBrowserToDock(context),
    minimizeBrowserToPrevious: () => minimizeBrowserToPrevious(context),
    collapseBrowserToControl: () => collapseBrowserToControl(context),
    beginBrowserElementPicker: (kind) => beginBrowserElementPicker(context, kind),
    acceptBrowserElementSelection: (value) => acceptBrowserElementSelection(context, value),
    cancelBrowserAnnotation: () => cancelBrowserAnnotation(context),
    queueBrowserAnnotation: (value) => queueBrowserAnnotation(context, value),
    removeBrowserAnnotation: (id) => removeBrowserAnnotation(context, id),
    captureBrowserWorkspace: () => captureBrowserWorkspace(context),
    captureBrowserMarkup: (options) => captureBrowserMarkup(context, options),
    formatBrowserFeedback,
    stageBrowserFeedbackPreview: (options) => stageBrowserFeedbackPreview(context, options)
  };
}

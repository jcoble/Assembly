/**
 * Browser presentation contracts shared by the model, socket adapter and
 * Svelte surfaces. Deliberately data-only: no DOM or host imports.
 */

export type BrowserPresentationMode = 'docked' | 'floating' | 'maximized' | 'collapsed';

export type BrowserInteractionMode = 'browse' | 'picking' | 'region' | 'drawing' | 'erasing';

export type BrowserPanelTool = 'browse' | 'element' | 'region' | 'drawing' | 'erasing';

export type BrowserViewportPreset =
  | 'responsive'
  | 'mobile-s'
  | 'mobile-m'
  | 'mobile-l'
  | 'tablet'
  | 'laptop'
  | 'laptop-l'
  | 'desktop'
  | 'custom';

export type BrowserLoadState = 'idle' | 'loading' | 'loaded' | 'error';

export type BrowserFeedbackKind = 'grab' | 'annotation' | 'markup';

export type BrowserFeedbackIntent = 'change' | 'question' | 'context';

export interface BrowserFloatingBounds {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface BrowserViewport {
  preset: BrowserViewportPreset;
  width: number | null;
  height: number | null;
}

export interface BrowserRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface BrowserElementMetadata {
  selector: string | null;
  role: string | null;
  accessibleName: string | null;
  textSnippet: string | null;
  rect: BrowserRect | null;
  classes: string[];
  classCount: number;
}

export interface BrowserProfileSummary {
  id: string;
  label: string;
}

export interface BrowserTabState {
  id: string;
  workspaceId: string;
  url: string;
  inputUrl: string;
  title: string;
  loadState: BrowserLoadState;
  canGoBack: boolean;
  canGoForward: boolean;
  viewport: BrowserViewport;
  annotations: BrowserFeedbackAttachment[];
  generation: number;
  error: string | null;
}

export interface BrowserTabNavigationEvent {
  workspaceId: string;
  tabId: string;
  generation: number;
  url: string;
  title: string;
  canGoBack: boolean;
  canGoForward: boolean;
}

export interface BrowserElementSelection {
  workspaceId: string;
  tabId: string;
  generation: number;
  url: string;
  title: string;
  selector: string | null;
  accessibleName: string | null;
  textSnippet: string | null;
  imageAttachmentId: string | null;
  rect: BrowserRect | null;
  classes: string[];
  classCount: number;
  sourceHash: string;
}

export interface BrowserMarkupCapture {
  mimeType: string;
  bytes: readonly number[];
  width: number;
  height: number;
  sourceHash: string;
}

export interface BrowserPendingMarkup {
  workspaceId: string;
  tabId: string;
  generation: number;
  capture: BrowserMarkupCapture;
  note: string | null;
  intent: BrowserFeedbackIntent;
}

export interface BrowserFeedbackAttachment {
  readonly id: string;
  readonly kind: BrowserFeedbackKind;
  readonly workspaceId: string;
  readonly tabId: string;
  readonly generation: number;
  readonly url: string;
  readonly title: string;
  readonly selector: string | null;
  readonly accessibleName: string | null;
  readonly textSnippet: string | null;
  readonly note: string | null;
  readonly intent: BrowserFeedbackIntent;
  readonly imageAttachmentId: string | null;
  readonly createdAt: string;
  readonly sourceHash: string;
}

export interface BrowserWorkspaceState {
  workspaceId: string;
  ownedId: string | null;
  tabs: Record<string, BrowserTabState>;
  tabOrder: string[];
  activeTabId: string | null;
  presentation: BrowserPresentationMode;
  previousPresentation: BrowserPresentationMode | null;
  floatingBounds: BrowserFloatingBounds;
  interaction: BrowserInteractionMode;
  pendingSelection: BrowserElementSelection | null;
  pendingSelectionKind?: 'grab' | 'annotation' | null;
  pendingMarkup: BrowserPendingMarkup | null;
  queue: BrowserFeedbackAttachment[];
  markupCaptures?: Record<string, BrowserMarkupCapture>;
  profileSummary: BrowserProfileSummary | null;
  activeGeneration: number;
  lastGeneration: number;
  activated: boolean;
  error: string | null;
}

export interface BrowserWorkspaceCapture {
  workspaceId: string;
  ownedId: string | null;
  activeTabId: string | null;
  presentation: BrowserPresentationMode;
  previousPresentation: BrowserPresentationMode | null;
  floatingBounds: BrowserFloatingBounds;
  interaction: BrowserInteractionMode;
  pendingSelection: BrowserElementSelection | null;
  pendingMarkup: BrowserPendingMarkup | null;
  queue: BrowserFeedbackAttachment[];
  profileSummary: BrowserProfileSummary | null;
  activated: boolean;
  tabs: BrowserTabState[];
  activeGeneration: number;
}

export interface BrowserConversationAttachment {
  id: string;
  name: string;
  mimeType: string;
  path: string;
  previewUrl: string;
  originalUrl?: string;
  thumbnailMimeType?: string | null;
  thumbnailPath?: string | null;
  thumbnailByteLength?: number | null;
}

export interface BrowserConversationDraft {
  ownedId: string;
  generation: number;
  draft: string;
  attachments: BrowserConversationAttachment[];
}

export interface BrowserConversationBridge {
  read?(ownedId: string): BrowserConversationDraft | null;
  getDraft?(ownedId: string): BrowserConversationDraft | null;
  setDraft?(ownedId: string, draft: string): void | Promise<void>;
  setAttachments?(ownedId: string, attachments: BrowserConversationAttachment[]): void | Promise<void>;
  saveAttachment?(input: {
    ownedId: string;
    name: string;
    mimeType: string;
    bytes: readonly number[];
  }): BrowserConversationAttachment | Promise<BrowserConversationAttachment>;
}

export interface BrowserFeedbackPreview {
  status: 'ready' | 'empty' | 'stale-target' | 'draft-conflict' | 'attachment-error';
  queueRetained: boolean;
  attachment: BrowserFeedbackAttachment | null;
  currentDraft: string;
  mergedDraft: string;
  currentAttachments: BrowserConversationAttachment[];
  commit(): Promise<BrowserFeedbackStageResult>;
}

export interface BrowserFeedbackStageResult {
  status: 'staged' | 'empty' | 'stale-target' | 'draft-conflict' | 'attachment-error';
  queueRetained: boolean;
  attachment: BrowserFeedbackAttachment | null;
}

export interface BrowserElementSelectionInput {
  selector?: string | null;
  accessibleName?: string | null;
  textSnippet?: string | null;
  imageAttachmentId?: string | null;
  rect?: BrowserRect | null;
  classCount?: number;
  classes?: readonly string[];
  sourceHash?: string;
  url?: string;
  title?: string;
  generation?: number;
}

export interface BrowserAnnotationInput {
  kind?: BrowserFeedbackKind;
  note?: string | null;
  intent?: BrowserFeedbackIntent;
  imageAttachmentId?: string | null;
  createdAt?: string;
  sourceHash?: string;
  id?: string;
}

export interface BrowserMarkupInput {
  capture: BrowserMarkupCapture;
  note?: string | null;
  intent?: BrowserFeedbackIntent;
  id?: string;
  createdAt?: string;
}

export interface SessionBrowserTabWorkspace {
  id: string;
  url: string;
  inputUrl: string;
  title: string;
}

export interface SessionBrowserWorkspace {
  tabs: SessionBrowserTabWorkspace[];
  activeTabId: string | null;
}

export type BrowserBackendResult<T> = T | Promise<T>;

export interface BrowserBackendTabInput {
  workspaceId: string;
  tabId: string;
  generation: number;
  url: string;
  bounds?: BrowserFloatingBounds;
  viewport?: BrowserViewport;
  profileId?: string | null;
}

export interface BrowserBackendTabResult {
  tabId: string;
  generation: number;
}

export interface BrowserBackendNavigationInput {
  workspaceId: string;
  tabId: string;
  generation: number;
  url: string;
}

export interface BrowserBackendTarget {
  workspaceId: string;
  tabId: string;
  generation: number;
}

export interface BrowserBackendBoundsInput extends BrowserBackendTarget {
  bounds: BrowserFloatingBounds;
}

export interface BrowserBackendViewportInput extends BrowserBackendTarget {
  viewport: BrowserViewport;
}

export interface BrowserBackendPickerInput extends BrowserBackendTarget {
  mode: 'grab' | 'annotation';
}

export interface BrowserBackendRectInput extends BrowserBackendTarget {
  rect: BrowserRect;
}

export interface BrowserBackend {
  create_browser_tab(input: BrowserBackendTabInput): BrowserBackendResult<BrowserBackendTabResult>;
  set_browser_tab_bounds(input: BrowserBackendBoundsInput): BrowserBackendResult<void>;
  set_browser_tab_viewport?(input: BrowserBackendViewportInput): BrowserBackendResult<void>;
  show_browser_tab(input: BrowserBackendTarget): BrowserBackendResult<void>;
  hide_browser_workspace(input: { workspaceId: string }): BrowserBackendResult<void>;
  navigate_browser_tab(input: BrowserBackendNavigationInput): BrowserBackendResult<void>;
  reload_browser_tab(input: BrowserBackendTarget): BrowserBackendResult<void>;
  go_back_browser_tab(input: BrowserBackendTarget): BrowserBackendResult<void>;
  go_forward_browser_tab(input: BrowserBackendTarget): BrowserBackendResult<void>;
  close_browser_tab(input: BrowserBackendTarget): BrowserBackendResult<void>;
  arm_browser_element_picker(input: BrowserBackendPickerInput): BrowserBackendResult<void>;
  cancel_browser_element_picker(input: BrowserBackendTarget): BrowserBackendResult<void>;
  inspect_browser_rect(input: BrowserBackendRectInput): BrowserBackendResult<BrowserElementMetadata | null>;
  capture_browser_viewport(input: BrowserBackendTarget): BrowserBackendResult<BrowserMarkupCapture>;
  open_browser_tab_devtools?(input: BrowserBackendTarget): BrowserBackendResult<void>;
  open_browser_tab_external?(input: BrowserBackendTarget): BrowserBackendResult<void>;
}

export interface BrowserModelContext {
  workspace: BrowserWorkspaceState;
  backend?: BrowserBackend;
  now?: () => string;
  createId?: (kind: 'tab' | 'feedback' | 'attachment') => string;
  conversation?: BrowserConversationBridge;
}

export const DEFAULT_BROWSER_FLOATING_BOUNDS: BrowserFloatingBounds = {
  x: 72,
  y: 72,
  width: 720,
  height: 520
};

export function createBrowserWorkspace(input: {
  workspaceId?: string;
  ownedId?: string | null;
  profileSummary?: BrowserProfileSummary | null;
  floatingBounds?: BrowserFloatingBounds;
} = {}): BrowserWorkspaceState {
  return {
    workspaceId: input.workspaceId?.trim() || 'browser-workspace',
    ownedId: input.ownedId?.trim() || null,
    tabs: {},
    tabOrder: [],
    activeTabId: null,
    presentation: 'docked',
    previousPresentation: null,
    floatingBounds: { ...(input.floatingBounds ?? DEFAULT_BROWSER_FLOATING_BOUNDS) },
    interaction: 'browse',
    pendingSelection: null,
    pendingSelectionKind: null,
    pendingMarkup: null,
    queue: [],
    markupCaptures: {},
    profileSummary: input.profileSummary ? { ...input.profileSummary } : null,
    activeGeneration: 0,
    lastGeneration: 0,
    activated: false,
    error: null
  };
}

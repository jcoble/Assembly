import type {
  BrowserConversationBridge,
  BrowserConversationDraft,
  BrowserFeedbackAttachment,
  BrowserFeedbackPreview,
  BrowserFeedbackStageResult,
  BrowserMarkupCapture,
  BrowserModelContext,
  BrowserPendingMarkup,
  BrowserTabState,
  BrowserWorkspaceCapture
} from './webBrowserTypes.ts';

export interface BrowserCaptureOptions {
  forMarkup?: boolean;
  note?: string | null;
  intent?: 'change' | 'question' | 'context';
}

export interface BrowserFeedbackStageOptions {
  ownedId?: string;
  generation?: number;
  attachmentId?: string;
  bridge?: BrowserConversationBridge;
  conversation?: BrowserConversationBridge;
  draftSnapshot?: string;
  draft?: string;
  confirm?: boolean;
}

export class BrowserModelError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'BrowserModelError';
  }
}

export function describeBrowserError(error: unknown): string {
  if (error instanceof Error) return error.message;
  if (error && typeof error === 'object') {
    const { message, code } = error as { message?: unknown; code?: unknown };
    if (typeof message === 'string' && message) return message;
    if (typeof code === 'string' && code) return code;
  }
  return String(error);
}

function cloneTab(tab: BrowserTabState): BrowserTabState {
  return {
    ...tab,
    viewport: { ...tab.viewport },
    annotations: [...tab.annotations]
  };
}

export function captureBrowserWorkspaceFromContext(
  context: BrowserModelContext
): BrowserWorkspaceCapture {
  const tabs = context.workspace.tabOrder
    .map((id) => context.workspace.tabs[id])
    .filter(Boolean)
    .map(cloneTab);
  return {
    workspaceId: context.workspace.workspaceId,
    ownedId: context.workspace.ownedId,
    activeTabId: context.workspace.activeTabId,
    presentation: context.workspace.presentation,
    previousPresentation: context.workspace.previousPresentation,
    floatingBounds: { ...context.workspace.floatingBounds },
    interaction: context.workspace.interaction,
    pendingSelection: context.workspace.pendingSelection
      ? { ...context.workspace.pendingSelection }
      : null,
    pendingMarkup: context.workspace.pendingMarkup
      ? {
          ...context.workspace.pendingMarkup,
          capture: {
            ...context.workspace.pendingMarkup.capture,
            bytes: [...context.workspace.pendingMarkup.capture.bytes]
          }
        }
      : null,
    queue: [...context.workspace.queue],
    profileSummary: context.workspace.profileSummary
      ? { ...context.workspace.profileSummary }
      : null,
    activated: context.workspace.activated,
    tabs,
    activeGeneration: context.workspace.activeGeneration
  };
}

export async function captureBrowserMarkupFromContext(
  context: BrowserModelContext,
  options: Omit<BrowserCaptureOptions, 'forMarkup'> = {}
): Promise<BrowserMarkupCapture> {
  const tab = context.workspace.activeTabId
    ? context.workspace.tabs[context.workspace.activeTabId] ?? null
    : null;
  if (!tab) throw new BrowserModelError('Open a browser tab before capturing the viewport');

  const target = { workspaceId: tab.workspaceId, tabId: tab.id, generation: tab.generation };
  let capture: BrowserMarkupCapture | undefined;
  try {
    capture = await context.backend!.capture_browser_viewport(target);
  } catch (error) {
    context.workspace.error = describeBrowserError(error);
    throw error;
  }
  if (!capture) throw new BrowserModelError('The browser viewport could not be captured');

  const currentTab = context.workspace.tabs[tab.id];
  if (
    !currentTab ||
    currentTab.workspaceId !== tab.workspaceId ||
    currentTab.generation !== tab.generation ||
    context.workspace.activeTabId !== tab.id
  ) {
    return capture;
  }
  const pending: BrowserPendingMarkup = {
    workspaceId: tab.workspaceId,
    tabId: tab.id,
    generation: tab.generation,
    capture,
    note: options.note?.trim() || null,
    intent: options.intent ?? 'context'
  };
  context.workspace.pendingMarkup = pending;
  context.workspace.interaction = 'drawing';
  return capture;
}

export function formatBrowserFeedback(attachment: BrowserFeedbackAttachment): string {
  const lines = [
    `${attachment.kind === 'grab' ? 'Grabbed' : attachment.kind === 'markup' ? 'Marked up' : 'Annotated'} browser page`,
    `URL: ${attachment.url || 'No URL'}`,
    `Title: ${attachment.title || 'Untitled'}`,
    `Intent: ${attachment.intent}`
  ];
  if (attachment.selector) lines.push(`Selector: ${attachment.selector}`);
  if (attachment.accessibleName) lines.push(`Accessible name: ${attachment.accessibleName}`);
  if (attachment.textSnippet) lines.push(`Text: ${attachment.textSnippet}`);
  if (attachment.note) lines.push(`Note: ${attachment.note}`);
  if (attachment.imageAttachmentId) lines.push(`Image attachment: ${attachment.imageAttachmentId}`);
  return lines.join('\n');
}

function readConversation(
  bridge: BrowserConversationBridge | undefined,
  ownedId: string
): BrowserConversationDraft | null {
  return bridge?.read?.(ownedId) ?? bridge?.getDraft?.(ownedId) ?? null;
}

function attachmentBytesFor(
  context: BrowserModelContext,
  attachment: BrowserFeedbackAttachment
): readonly number[] | null {
  const capture = context.workspace.markupCaptures?.[attachment.imageAttachmentId ?? ''];
  return capture?.bytes ?? null;
}

function mergedDraft(currentDraft: string, attachment: BrowserFeedbackAttachment): string {
  const formatted = formatBrowserFeedback(attachment);
  return currentDraft.trim() ? `${currentDraft.trim()}\n\n${formatted}` : formatted;
}

function stageResult(
  status: BrowserFeedbackStageResult['status'],
  queueRetained: boolean,
  attachment: BrowserFeedbackAttachment | null
): BrowserFeedbackStageResult {
  return { status, queueRetained, attachment };
}

export function stageBrowserFeedbackPreviewFromContext(
  context: BrowserModelContext,
  options?: BrowserFeedbackStageOptions
): BrowserFeedbackPreview {
  const bridge = options?.bridge ?? options?.conversation ?? context.conversation;
  const attachment =
    context.workspace.queue.find((item) => !options?.attachmentId || item.id === options.attachmentId) ??
    null;
  const ownedId = options?.ownedId ?? context.workspace.ownedId;
  const generation = options?.generation ?? context.workspace.activeGeneration;
  const conversation = ownedId ? readConversation(bridge, ownedId) : null;
  const currentDraft = conversation?.draft ?? '';
  const currentAttachments = conversation?.attachments ? [...conversation.attachments] : [];
  const expectedDraft = options?.draftSnapshot ?? options?.draft;
  const stale =
    !attachment ||
    !ownedId ||
    !bridge ||
    !conversation ||
    ownedId !== context.workspace.ownedId ||
    generation !== context.workspace.activeGeneration ||
    conversation.generation !== generation;
  const conflict = !stale && expectedDraft !== undefined && expectedDraft !== currentDraft;
  const status: BrowserFeedbackPreview['status'] = !attachment
    ? 'empty'
    : stale
      ? 'stale-target'
      : conflict
        ? 'draft-conflict'
        : 'ready';
  const preview: BrowserFeedbackPreview = {
    status,
    queueRetained: true,
    attachment,
    currentDraft,
    mergedDraft:
      attachment && status === 'ready' ? mergedDraft(currentDraft, attachment) : currentDraft,
    currentAttachments,
    commit: async () => {
      if (!attachment || status !== 'ready') {
        return stageResult(status === 'ready' ? 'empty' : status, true, attachment);
      }
      if (!bridge) return stageResult('attachment-error', true, attachment);
      const latestConversation = ownedId ? readConversation(bridge, ownedId) : null;
      if (
        !ownedId ||
        !latestConversation ||
        ownedId !== context.workspace.ownedId ||
        generation !== context.workspace.activeGeneration ||
        latestConversation.generation !== generation
      ) {
        return stageResult('stale-target', true, attachment);
      }
      if (expectedDraft !== undefined && latestConversation?.draft !== expectedDraft) {
        return stageResult('draft-conflict', true, attachment);
      }
      try {
        let nextAttachments = [...(latestConversation?.attachments ?? currentAttachments)];
        const bytes = attachmentBytesFor(context, attachment);
        if (bytes && bridge?.saveAttachment && attachment.imageAttachmentId) {
          const saved = await bridge.saveAttachment({
            ownedId,
            name: `${attachment.id}.png`,
            mimeType: 'image/png',
            bytes
          });
          nextAttachments = [...nextAttachments, saved];
        }
        if (bridge?.setDraft) {
          await bridge.setDraft(
            ownedId,
            mergedDraft(latestConversation?.draft ?? currentDraft, attachment)
          );
        }
        if (bridge?.setAttachments) await bridge.setAttachments(ownedId, nextAttachments);
        context.workspace.queue = context.workspace.queue.filter(
          (item) => item.id !== attachment.id
        );
        const tab = context.workspace.tabs[attachment.tabId];
        if (tab) tab.annotations = tab.annotations.filter((item) => item.id !== attachment.id);
        if (attachment.imageAttachmentId && context.workspace.markupCaptures) {
          delete context.workspace.markupCaptures[attachment.imageAttachmentId];
        }
        return stageResult('staged', false, attachment);
      } catch (error) {
        context.workspace.error = describeBrowserError(error);
        return stageResult('attachment-error', true, attachment);
      }
    }
  };
  if (options?.confirm) void preview.commit();
  return preview;
}

import {
  BROWSER_MAX_ANNOTATIONS_PER_TAB,
  canAddBrowserAnnotation,
  createImmutableBrowserFeedbackAttachment,
  isExactBrowserTarget,
  pendingMarkupFromInput,
  selectionFromElementInput
} from './webBrowserAnnotations.ts';
import {
  browserBoundsEqual,
  clampBrowserFloatingBounds,
  type BrowserWindowSize
} from './webBrowserBounds.ts';
import { BrowserModelError } from './webBrowserFeedbackStaging.ts';
import {
  activeTab,
  backendTarget,
  callBackend,
  contextFor,
  idFor,
  isContext,
  isCurrentBackendTarget,
  isCurrentBrowserWorkspace,
  isWorkspace,
  nowFor,
  setWorkspaceError
} from './webBrowserModelContext.ts';
import {
  isExpandedBrowserMode,
  restorePresentationTarget,
  transitionBrowserPresentation
} from './webBrowserPresentation.ts';
import type {
  BrowserAnnotationInput,
  BrowserElementSelectionInput,
  BrowserFeedbackAttachment,
  BrowserFloatingBounds,
  BrowserMarkupInput,
  BrowserModelContext,
  BrowserPresentationMode,
  BrowserWorkspaceState
} from './webBrowserTypes.ts';

export interface BrowserPresentationOptions {
  bounds?: Partial<BrowserFloatingBounds>;
  window?: BrowserWindowSize;
  minSize?: { minWidth?: number; minHeight?: number };
}

export function setBrowserPresentationMode(
  first: BrowserPresentationMode | BrowserWorkspaceState | BrowserModelContext,
  second?: BrowserPresentationMode | BrowserModelContext,
  third?: BrowserPresentationOptions
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const mode = (
    typeof first === 'string' ? first : typeof second === 'string' ? second : 'docked'
  ) as BrowserPresentationMode;
  if (!['docked', 'floating', 'maximized', 'collapsed'].includes(mode)) {
    throw new BrowserModelError('Unknown browser presentation mode');
  }
  const options = third ?? {};
  if (options.bounds || options.window) {
    const next = clampBrowserFloatingBounds(
      { ...context.workspace.floatingBounds, ...(options.bounds ?? {}) },
      options.window ?? {
        width: Math.max(
          1,
          context.workspace.floatingBounds.x + context.workspace.floatingBounds.width
        ),
        height: Math.max(
          1,
          context.workspace.floatingBounds.y + context.workspace.floatingBounds.height
        )
      },
      options.minSize
    );
    if (!browserBoundsEqual(context.workspace.floatingBounds, next)) {
      context.workspace.floatingBounds = next;
    }
  }
  const transition = transitionBrowserPresentation(
    context.workspace.presentation,
    context.workspace.previousPresentation,
    mode
  );
  context.workspace.presentation = transition.presentation;
  context.workspace.previousPresentation = transition.previousPresentation;
  const tab = activeTab(context);
  if (tab && isExpandedBrowserMode(mode)) {
    const target = backendTarget(tab);
    callBackend(
      context,
      () => context.backend!.show_browser_tab(target),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, target)
    );
    callBackend(
      context,
      () =>
        context.backend!.set_browser_tab_bounds({
          ...target,
          bounds: context.workspace.floatingBounds
        }),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, target)
    );
  } else if (mode === 'collapsed') {
    const workspaceId = context.workspace.workspaceId;
    callBackend(
      context,
      () => context.backend!.hide_browser_workspace({ workspaceId }),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBrowserWorkspace(context, workspaceId)
    );
  }
  return context.workspace;
}

export function expandBrowserFrom(
  first?: BrowserPresentationMode | BrowserWorkspaceState | BrowserModelContext,
  second?: BrowserPresentationMode | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const requested =
    typeof first === 'string' ? first : typeof second === 'string' ? second : undefined;
  const from =
    requested && ['docked', 'collapsed', 'floating', 'maximized'].includes(requested)
      ? (requested as BrowserPresentationMode)
      : context.workspace.presentation;
  const target = from === 'maximized' ? 'maximized' : 'floating';
  context.workspace.previousPresentation = from === 'collapsed' ? 'docked' : from;
  return setBrowserPresentationMode(context, target);
}

export function restoreBrowserToDock(
  target?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceState {
  return setBrowserPresentationMode(contextFor(target), 'docked');
}

export function minimizeBrowserToPrevious(
  target?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceState {
  const context = contextFor(target);
  const targetMode = restorePresentationTarget(
    context.workspace.presentation,
    context.workspace.previousPresentation
  );
  const result = setBrowserPresentationMode(context, targetMode);
  if (targetMode === 'collapsed') {
    const workspaceId = context.workspace.workspaceId;
    callBackend(
      context,
      () => context.backend!.hide_browser_workspace({ workspaceId }),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBrowserWorkspace(context, workspaceId)
    );
  }
  return result;
}

export function collapseBrowserToControl(
  target?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceState {
  return setBrowserPresentationMode(contextFor(target), 'collapsed');
}

export function beginBrowserElementPicker(
  first?: BrowserWorkspaceState | BrowserModelContext | 'grab' | 'annotation',
  second?: 'grab' | 'annotation' | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const kind = (
    typeof first === 'string' ? first : typeof second === 'string' ? second : 'annotation'
  ) as 'grab' | 'annotation';
  const tab = activeTab(context);
  if (!tab) throw new BrowserModelError('Open a browser tab before selecting an element');
  context.workspace.interaction = 'picking';
  context.workspace.pendingSelection = null;
  context.workspace.pendingSelectionKind = kind;
  context.workspace.pendingMarkup = null;
  const target = backendTarget(tab);
  callBackend(
    context,
    () => context.backend!.arm_browser_element_picker({ ...target, mode: kind }),
    (error) => setWorkspaceError(context, error),
    () => isCurrentBackendTarget(context, target)
  );
  return context.workspace;
}

export function acceptBrowserElementSelection(
  first: BrowserElementSelectionInput | BrowserWorkspaceState | BrowserModelContext,
  second?: BrowserElementSelectionInput | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const input = (
    isWorkspace(first) || isContext(first) ? second : first
  ) as BrowserElementSelectionInput;
  const tab = activeTab(context);
  if (!tab) throw new BrowserModelError('Open a browser tab before accepting a selection');
  const selection = selectionFromElementInput(tab, input ?? {});
  if (selection.generation !== tab.generation) {
    throw new BrowserModelError('The selected page is stale; select the element again');
  }
  context.workspace.pendingSelection = selection;
  context.workspace.pendingSelectionKind ??= 'annotation';
  context.workspace.pendingMarkup = null;
  context.workspace.interaction = 'region';
  return context.workspace;
}

export function cancelBrowserAnnotation(
  target?: BrowserWorkspaceState | BrowserModelContext
): BrowserWorkspaceState {
  const context = contextFor(target);
  const tab = activeTab(context);
  if (tab) {
    const backend = backendTarget(tab);
    callBackend(
      context,
      () => context.backend!.cancel_browser_element_picker(backend),
      (error) => setWorkspaceError(context, error),
      () => isCurrentBackendTarget(context, backend)
    );
  }
  context.workspace.pendingSelection = null;
  context.workspace.pendingSelectionKind = null;
  context.workspace.pendingMarkup = null;
  context.workspace.interaction = 'browse';
  return context.workspace;
}

function queueAttachment(
  context: BrowserModelContext,
  input: BrowserAnnotationInput = {}
): BrowserFeedbackAttachment {
  const tab = activeTab(context);
  if (!tab) throw new BrowserModelError('Open a browser tab before adding feedback');
  if (!canAddBrowserAnnotation(tab)) {
    throw new BrowserModelError(
      `A tab can have at most ${BROWSER_MAX_ANNOTATIONS_PER_TAB} annotations`
    );
  }
  const selection = context.workspace.pendingSelection;
  if (!selection) throw new BrowserModelError('Select a page element before adding feedback');
  if (!isExactBrowserTarget(selection, tab.workspaceId, tab.id, tab.generation)) {
    throw new BrowserModelError('The selected page is stale; select the element again');
  }
  const kind = input.kind ?? context.workspace.pendingSelectionKind ?? 'annotation';
  const id = input.id?.trim() || idFor(context, 'feedback');
  const attachment = createImmutableBrowserFeedbackAttachment({
    id,
    kind,
    workspaceId: tab.workspaceId,
    tabId: tab.id,
    generation: tab.generation,
    url: selection.url,
    title: selection.title,
    selector: selection.selector,
    accessibleName: selection.accessibleName,
    textSnippet: selection.textSnippet,
    note: kind === 'grab' ? null : input.note,
    intent: kind === 'grab' ? 'context' : input.intent,
    imageAttachmentId: input.imageAttachmentId ?? selection.imageAttachmentId,
    createdAt: nowFor(context, input.createdAt),
    sourceHash: input.sourceHash ?? selection.sourceHash
  });
  tab.annotations = [...tab.annotations, attachment];
  context.workspace.queue = [...context.workspace.queue, attachment];
  context.workspace.pendingSelection = null;
  context.workspace.pendingSelectionKind = null;
  context.workspace.interaction = 'browse';
  return attachment;
}

function queueMarkup(
  context: BrowserModelContext,
  input: BrowserMarkupInput
): BrowserFeedbackAttachment {
  const tab = activeTab(context);
  if (!tab) throw new BrowserModelError('Open a browser tab before adding feedback');
  if (!canAddBrowserAnnotation(tab)) {
    throw new BrowserModelError(
      `A tab can have at most ${BROWSER_MAX_ANNOTATIONS_PER_TAB} annotations`
    );
  }
  const pending = pendingMarkupFromInput(tab, input);
  const id = input.id?.trim() || idFor(context, 'feedback');
  const imageAttachmentId = `browser-image:${id}`;
  const attachment = createImmutableBrowserFeedbackAttachment({
    id,
    kind: 'markup',
    workspaceId: tab.workspaceId,
    tabId: tab.id,
    generation: tab.generation,
    url: tab.url,
    title: tab.title,
    note: input.note,
    intent: input.intent,
    imageAttachmentId,
    createdAt: nowFor(context, input.createdAt),
    sourceHash: pending.capture.sourceHash
  });
  tab.annotations = [...tab.annotations, attachment];
  context.workspace.queue = [...context.workspace.queue, attachment];
  context.workspace.pendingMarkup = null;
  context.workspace.interaction = 'browse';
  context.workspace.markupCaptures ??= {};
  context.workspace.markupCaptures[imageAttachmentId] = pending.capture;
  return attachment;
}

export function queueBrowserAnnotation(
  first?:
    | BrowserWorkspaceState
    | BrowserModelContext
    | BrowserAnnotationInput
    | BrowserMarkupInput,
  second?: BrowserAnnotationInput | BrowserMarkupInput | BrowserModelContext
): BrowserFeedbackAttachment | null {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const input = (isWorkspace(first) || isContext(first) ? second : first) as
    | BrowserAnnotationInput
    | BrowserMarkupInput
    | undefined;
  if (!input && context.workspace.pendingMarkup) {
    return queueMarkup(context, {
      capture: context.workspace.pendingMarkup.capture,
      note: context.workspace.pendingMarkup.note,
      intent: context.workspace.pendingMarkup.intent
    });
  }
  if (input && 'capture' in input && input.capture) {
    return queueMarkup(context, input as BrowserMarkupInput);
  }
  return queueAttachment(context, (input as BrowserAnnotationInput | undefined) ?? {});
}

export function removeBrowserAnnotation(
  first: string | BrowserWorkspaceState | BrowserModelContext,
  second?: string | BrowserModelContext
): BrowserWorkspaceState {
  const context =
    isWorkspace(first) || isContext(first) ? contextFor(first, second) : contextFor(second);
  const id = typeof first === 'string' ? first : typeof second === 'string' ? second : '';
  context.workspace.queue = context.workspace.queue.filter((item) => item.id !== id);
  for (const tab of Object.values(context.workspace.tabs)) {
    tab.annotations = tab.annotations.filter((item) => item.id !== id);
  }
  return context.workspace;
}

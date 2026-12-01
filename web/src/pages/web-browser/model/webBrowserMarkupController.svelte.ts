import { sendBrowserMarkupToChat } from '../api/webBrowserSocket.ts';
import {
  compositeAnnotations,
  liveShapes,
  type AnnotationShape,
  type PlacedAnnotationShape
} from '../lib/annotationComposite.ts';
import {
  overlayPointToViewport,
  overlayPointToViewportUnclamped,
  overlayRectToViewport,
  renderedImageBox,
  resolveViewportSize,
  viewportPointToOverlay,
  viewportRectToOverlay,
  type RenderedImageBox,
  type Size2D
} from '../lib/annotationGeometry.ts';
import {
  addAnnotation,
  composeMarks,
  labelAnnotation,
  numberAnnotations,
  removeAnnotation,
  type AnnotationBox,
  type BrowserAnnotation
} from '../lib/annotationList.ts';
import {
  elementTagFromSelector,
  formatAnnotationRequest
} from '../lib/browserAttachmentNote.ts';
import { describeBrowserError } from './webBrowserModel.ts';
import { browser } from './webBrowserStore.svelte.ts';
import type {
  BrowserElementMetadata,
  BrowserMarkupCapture,
  BrowserPanelTool,
  BrowserRect,
  BrowserTabState
} from './webBrowserTypes.ts';

const NOTHING_ERASED: ReadonlySet<string> = new Set();

function currentDevicePixelRatio(): number {
  return typeof window !== 'undefined' &&
    typeof window.devicePixelRatio === 'number' &&
    window.devicePixelRatio > 0
    ? window.devicePixelRatio
    : 1;
}

export interface WebBrowserMarkupOptions {
  getActiveTab: () => BrowserTabState | null;
  getOwnedId: () => string | null;
  getRoot: () => string;
  getViewportSize?: () => Size2D | null;
}

export function createWebBrowserMarkupState(options: WebBrowserMarkupOptions) {
  let tool = $state<BrowserPanelTool>('browse');
  let description = $state('');
  let busy = $state(false);
  let failure = $state('');

  // Stored in live-viewport CSS coordinates so marks stay locked to the screenshot on resize/expand.
  let annotations = $state<BrowserAnnotation[]>([]);
  let strokes = $state<PlacedAnnotationShape[]>([]);
  let editingId = $state<string | null>(null);
  let listOpen = $state(false);
  let layerSize = $state<Size2D>({ width: 0, height: 0 });
  let viewportSize = $state<Size2D>({ width: 0, height: 0 });

  let capture = $state<BrowserMarkupCapture | null>(null);
  let backdrop = $state<string | null>(null);
  let markupActive = $state(false);
  let hoveredViewport = $state<BrowserRect | null>(null);

  let askingPage = false;
  let pendingPoint: { x: number; y: number } | null = null;
  let hoverEpoch = 0;
  let nextMarkId = 0;

  const captureSize = $derived<Size2D>(
    capture && capture.width > 0 && capture.height > 0
      ? { width: capture.width, height: capture.height }
      : viewportSize
  );
  const effectiveViewportSize = $derived<Size2D>(
    resolveViewportSize(viewportSize, captureSize, currentDevicePixelRatio())
  );
  const renderedBox = $derived<RenderedImageBox>(
    renderedImageBox(layerSize, captureSize, 'top-center')
  );

  const overlayAnnotations = $derived<BrowserAnnotation[]>(
    annotations.map((item) => {
      const projected = viewportRectToOverlay(item.box, renderedBox, effectiveViewportSize);
      const box: AnnotationBox =
        item.box.kind === 'element'
          ? { kind: 'element', ...projected, tag: item.box.tag }
          : { kind: 'region', ...projected };
      return {
        ...item,
        box,
        pin: viewportPointToOverlay(item.pin, renderedBox, effectiveViewportSize)
      };
    })
  );

  const overlayStrokes = $derived<PlacedAnnotationShape[]>(
    strokes.map((entry) => {
      if (entry.shape.kind !== 'stroke') return entry;
      return {
        id: entry.id,
        shape: {
          kind: 'stroke',
          points: entry.shape.points.map((point) =>
            viewportPointToOverlay(point, renderedBox, effectiveViewportSize)
          )
        }
      };
    })
  );

  const hovered = $derived<BrowserRect | null>(
    hoveredViewport
      ? viewportRectToOverlay(hoveredViewport, renderedBox, effectiveViewportSize)
      : null
  );
  const marks = $derived(
    liveShapes(composeMarks(overlayAnnotations, overlayStrokes), NOTHING_ERASED)
  );
  const numbered = $derived(numberAnnotations(overlayAnnotations));
  const showsStill = $derived(backdrop !== null || markupActive);
  const canSend = $derived(
    Boolean(options.getOwnedId()) && Boolean(browser.url) && Boolean(options.getActiveTab())
  );
  const readyToSend = $derived(
    canSend && (description.trim().length > 0 || annotations.length > 0 || strokes.length > 0)
  );
  const annotatingHost = $derived.by(() => {
    try {
      return new URL(browser.url).host || browser.url;
    } catch {
      return browser.url || 'Current page';
    }
  });

  function markId(): string {
    nextMarkId += 1;
    return `mark-${nextMarkId}`;
  }

  function say(error: unknown): void {
    failure = describeBrowserError(error);
  }

  function setFailure(message: string): void {
    failure = message;
  }

  async function captureNow(): Promise<{ shot: BrowserMarkupCapture; viewport: Size2D }> {
    const activeTab = options.getActiveTab();
    if (!activeTab) throw new Error('Open a page before marking it up.');
    const hostViewport = options.getViewportSize?.() ?? null;
    const shot = await browser.backend.capture_browser_viewport({
      workspaceId: activeTab.workspaceId,
      tabId: activeTab.id,
      generation: activeTab.generation
    });
    const viewport = resolveViewportSize(
      hostViewport,
      { width: shot.width, height: shot.height },
      currentDevicePixelRatio()
    );
    return { shot, viewport };
  }

  function showStill(shot: BrowserMarkupCapture, capturedViewport: Size2D): void {
    if (backdrop) URL.revokeObjectURL(backdrop);
    capture = shot;
    viewportSize = capturedViewport;
    markupActive = true;
    backdrop = URL.createObjectURL(
      new Blob([Uint8Array.from(shot.bytes)], { type: shot.mimeType || 'image/png' })
    );
  }

  function stopHover(): void {
    hoverEpoch += 1;
    pendingPoint = null;
    hoveredViewport = null;
  }

  function dropStill(): void {
    stopHover();
    if (backdrop) URL.revokeObjectURL(backdrop);
    backdrop = null;
    capture = null;
    viewportSize = { width: 0, height: 0 };
    markupActive = false;
    annotations = [];
    strokes = [];
    editingId = null;
    listOpen = false;
  }

  function discard(): void {
    tool = 'browse';
    description = '';
    failure = '';
    dropStill();
  }

  async function chooseTool(next: BrowserPanelTool): Promise<void> {
    failure = '';
    stopHover();
    if (next === 'browse') {
      tool = 'browse';
      return;
    }
    if (!capture && !markupActive) {
      try {
        const captured = await captureNow();
        showStill(captured.shot, captured.viewport);
      } catch (error) {
        say(error);
        tool = 'browse';
        return;
      }
    }
    tool = next;
  }

  function storeViewportAnnotation(
    box: AnnotationBox,
    metadata: BrowserElementMetadata | null,
    pin?: { x: number; y: number }
  ): void {
    const id = markId();
    annotations = addAnnotation(annotations, {
      id,
      box,
      pin: pin ?? { x: box.x, y: box.y },
      label: '',
      tag:
        box.kind === 'element'
          ? box.tag
          : elementTagFromSelector(metadata?.selector) ?? 'region',
      selector: metadata?.selector ?? null,
      role: metadata?.role ?? null,
      accessibleName: metadata?.accessibleName ?? null,
      textSnippet: metadata?.textSnippet ?? null,
      classes: metadata?.classes ?? []
    });
    editingId = id;
  }

  async function addShape(shape: AnnotationShape): Promise<void> {
    if (shape.kind === 'stroke') {
      const vpPoints = shape.points.map((point) =>
        overlayPointToViewportUnclamped(point, renderedBox, effectiveViewportSize)
      );
      strokes = [...strokes, { id: markId(), shape: { kind: 'stroke', points: vpPoints } }];
      return;
    }
    const vpRect = overlayRectToViewport(shape, renderedBox, effectiveViewportSize);
    if (!vpRect) return;

    const activeTab = options.getActiveTab();
    let metadata: BrowserElementMetadata | null = null;
    if (vpRect.width > 0 && vpRect.height > 0 && activeTab) {
      try {
        metadata = await browser.backend.inspect_browser_rect({
          workspaceId: activeTab.workspaceId,
          tabId: activeTab.id,
          generation: activeTab.generation,
          rect: vpRect
        });
      } catch (error) {
        say(error);
      }
    }
    const box: AnnotationBox =
      shape.kind === 'element'
        ? { kind: 'element', ...vpRect, tag: shape.tag }
        : { kind: 'region', ...vpRect };
    storeViewportAnnotation(box, metadata, { x: vpRect.x, y: vpRect.y });
  }

  async function elementAt(point: { x: number; y: number }): Promise<BrowserElementMetadata | null> {
    const activeTab = options.getActiveTab();
    if (!activeTab) return null;
    return await browser.backend.inspect_browser_rect({
      workspaceId: activeTab.workspaceId,
      tabId: activeTab.id,
      generation: activeTab.generation,
      rect: { x: Math.max(0, point.x), y: Math.max(0, point.y), width: 1, height: 1 }
    });
  }

  function hoverAt(point: { x: number; y: number } | null): void {
    if (!point) {
      stopHover();
      return;
    }
    const vpPoint = overlayPointToViewport(point, renderedBox, effectiveViewportSize);
    if (!vpPoint) {
      stopHover();
      return;
    }
    pendingPoint = vpPoint;
    if (askingPage) return;
    void inspectPendingHoverPoints();
  }

  async function inspectPendingHoverPoints(): Promise<void> {
    askingPage = true;
    try {
      while (pendingPoint) {
        const asked = pendingPoint;
        const epoch = hoverEpoch;
        pendingPoint = null;
        const found = await elementAt(asked);
        if (epoch !== hoverEpoch) return;
        hoveredViewport = found?.rect ?? null;
      }
    } catch {
      hoveredViewport = null;
    } finally {
      askingPage = false;
    }
  }

  async function pickAt(point: { x: number; y: number }): Promise<void> {
    pendingPoint = null;
    const vpPoint = overlayPointToViewport(point, renderedBox, effectiveViewportSize);
    if (!vpPoint) return;

    const epoch = hoverEpoch;
    let metadata: BrowserElementMetadata | null = null;
    try {
      metadata = await elementAt(vpPoint);
    } catch (error) {
      say(error);
      return;
    }
    const rect = metadata?.rect;
    if (!rect || rect.width < 1 || rect.height < 1) {
      failure = 'Nothing on the page answered for that spot.';
      return;
    }
    if (epoch === hoverEpoch) hoveredViewport = rect;
    storeViewportAnnotation(
      {
        kind: 'element',
        x: rect.x,
        y: rect.y,
        width: rect.width,
        height: rect.height,
        tag: elementTagFromSelector(metadata?.selector) ?? 'element'
      },
      metadata,
      vpPoint
    );
  }

  function forgetAnnotation(id: string): void {
    annotations = removeAnnotation(annotations, id);
    if (editingId === id) editingId = null;
    if (annotations.length === 0) listOpen = false;
  }

  function eraseShape(id: string): void {
    if (annotations.some((item) => item.id === id)) {
      forgetAnnotation(id);
      return;
    }
    strokes = strokes.filter((item) => item.id !== id);
  }

  async function send(): Promise<void> {
    if (busy || !canSend) return;
    busy = true;
    failure = '';
    editingId = null;
    try {
      const targetOwnedId = options.getOwnedId();
      if (!targetOwnedId) {
        failure = 'Select a chat session before sending browser markup.';
        return;
      }
      const noteText = formatAnnotationRequest({
        url: browser.url,
        description,
        annotations: numbered.map((item) => ({
          number: item.number,
          tag: item.tag,
          role: item.role,
          label: item.label,
          selector: item.selector,
          accessibleName: item.accessibleName,
          textSnippet: item.textSnippet,
          classes: item.classes
        }))
      });
      const shot = capture ?? (await captureNow()).shot;
      const surface =
        renderedBox.width > 0 && renderedBox.height > 0
          ? renderedBox
          : effectiveViewportSize.width > 0 && effectiveViewportSize.height > 0
            ? effectiveViewportSize
            : { width: shot.width, height: shot.height };
      const file = await compositeAnnotations(
        shot,
        marks.map((mark) => mark.shape),
        surface,
        { url: browser.url }
      );
      await sendBrowserMarkupToChat({ ownedId: targetOwnedId, text: noteText, file });
      description = '';
      tool = 'browse';
      dropStill();
    } catch (error) {
      say(error);
    } finally {
      busy = false;
    }
  }

  function dispose(): void {
    if (backdrop) URL.revokeObjectURL(backdrop);
  }

  return {
    get tool() {
      return tool;
    },
    get description() {
      return description;
    },
    get busy() {
      return busy;
    },
    get failure() {
      return failure;
    },
    get annotations() {
      return annotations;
    },
    get strokes() {
      return strokes;
    },
    get editingId() {
      return editingId;
    },
    get listOpen() {
      return listOpen;
    },
    get layerSize() {
      return layerSize;
    },
    get renderedBox() {
      return renderedBox;
    },
    get backdrop() {
      return backdrop;
    },
    get hovered() {
      return hovered;
    },
    get marks() {
      return marks;
    },
    get numbered() {
      return numbered;
    },
    get showsStill() {
      return showsStill;
    },
    get canSend() {
      return canSend;
    },
    get readyToSend() {
      return readyToSend;
    },
    get annotatingHost() {
      return annotatingHost;
    },
    say,
    setFailure,
    dropStill,
    discard,
    chooseTool,
    addShape,
    hoverAt,
    pickAt,
    eraseShape,
    forgetAnnotation,
    label(id: string, text: string) {
      annotations = labelAnnotation(annotations, id, text);
    },
    setEditingId(id: string | null) {
      editingId = id;
    },
    toggleList() {
      listOpen = !listOpen;
    },
    setDescription(value: string) {
      description = value;
    },
    setLayerSize(size: Size2D) {
      layerSize = size;
    },
    send,
    dispose
  };
}

import { BackendGapError } from '@/shared/api';

import { sendBrowserMarkupToChat } from '../api/webBrowserSocket.ts';
import {
  compositeAnnotations,
  liveShapes,
  type AnnotationShape,
  type PlacedAnnotationShape
} from '../lib/annotationComposite.ts';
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

export interface WebBrowserMarkupOptions {
  getActiveTab: () => BrowserTabState | null;
  getOwnedId: () => string | null;
  getRoot: () => string;
}

export function createWebBrowserMarkupState(options: WebBrowserMarkupOptions) {
  let tool = $state<BrowserPanelTool>('browse');
  let description = $state('');
  let busy = $state(false);
  let failure = $state('');

  let annotations = $state<BrowserAnnotation[]>([]);
  let strokes = $state<PlacedAnnotationShape[]>([]);
  let editingId = $state<string | null>(null);
  let listOpen = $state(false);
  let layerSize = $state({ width: 0, height: 0 });

  let capture = $state<BrowserMarkupCapture | null>(null);
  let backdrop = $state<string | null>(null);
  let markupActive = $state(false);
  let hovered = $state<BrowserRect | null>(null);

  let askingPage = false;
  let pendingPoint: { x: number; y: number } | null = null;
  let hoverEpoch = 0;
  let nextMarkId = 0;

  const marks = $derived(liveShapes(composeMarks(annotations, strokes), NOTHING_ERASED));
  const numbered = $derived(numberAnnotations(annotations));
  const showsStill = $derived(backdrop !== null || markupActive);
  const canSend = $derived(
    Boolean(options.getOwnedId() || options.getRoot()) &&
      Boolean(browser.url) &&
      Boolean(options.getActiveTab())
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

  async function captureNow(): Promise<BrowserMarkupCapture> {
    const activeTab = options.getActiveTab();
    if (!activeTab) throw new Error('Open a page before marking it up.');
    return await browser.backend.capture_browser_viewport({
      workspaceId: activeTab.workspaceId,
      tabId: activeTab.id,
      generation: activeTab.generation
    });
  }

  function showStill(shot: BrowserMarkupCapture): void {
    if (backdrop) URL.revokeObjectURL(backdrop);
    capture = shot;
    markupActive = true;
    backdrop = URL.createObjectURL(
      new Blob([Uint8Array.from(shot.bytes)], { type: shot.mimeType || 'image/png' })
    );
  }

  function stopHover(): void {
    hoverEpoch += 1;
    pendingPoint = null;
    hovered = null;
  }

  function dropStill(): void {
    stopHover();
    if (backdrop) URL.revokeObjectURL(backdrop);
    backdrop = null;
    capture = null;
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
        showStill(await captureNow());
      } catch (error) {
        say(error);
        if (error instanceof BackendGapError) {
          // Keep the annotation canvas & mini-composer interactive even before
          // native webview screenshot capture is wired in .NET.
          markupActive = true;
          tool = next;
          return;
        }
        tool = 'browse';
        return;
      }
    }
    tool = next;
  }

  async function addShape(
    shape: AnnotationShape,
    supplied?: BrowserElementMetadata | null,
    pin?: { x: number; y: number }
  ): Promise<void> {
    if (shape.kind === 'stroke') {
      strokes = [...strokes, { id: markId(), shape }];
      return;
    }
    const activeTab = options.getActiveTab();
    let metadata = supplied ?? null;
    if (!metadata && shape.width > 0 && shape.height > 0 && activeTab) {
      try {
        metadata = await browser.backend.inspect_browser_rect({
          workspaceId: activeTab.workspaceId,
          tabId: activeTab.id,
          generation: activeTab.generation,
          rect: { x: shape.x, y: shape.y, width: shape.width, height: shape.height }
        });
      } catch (error) {
        if (!(error instanceof BackendGapError)) say(error);
      }
    }
    const id = markId();
    annotations = addAnnotation(annotations, {
      id,
      box: shape as AnnotationBox,
      pin: pin ?? { x: shape.x, y: shape.y },
      label: '',
      tag:
        shape.kind === 'element'
          ? shape.tag
          : elementTagFromSelector(metadata?.selector) ?? 'region',
      selector: metadata?.selector ?? null,
      role: metadata?.role ?? null,
      accessibleName: metadata?.accessibleName ?? null,
      textSnippet: metadata?.textSnippet ?? null,
      classes: metadata?.classes ?? []
    });
    editingId = id;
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
    pendingPoint = point;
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
        hovered = found?.rect ?? null;
      }
    } catch {
      hovered = null;
    } finally {
      askingPage = false;
    }
  }

  async function pickAt(point: { x: number; y: number }): Promise<void> {
    pendingPoint = null;
    const epoch = hoverEpoch;
    let metadata: BrowserElementMetadata | null = null;
    try {
      metadata = await elementAt(point);
    } catch (error) {
      say(error);
      if (error instanceof BackendGapError) {
        await addShape(
          {
            kind: 'element',
            x: Math.max(0, point.x - 40),
            y: Math.max(0, point.y - 16),
            width: 80,
            height: 32,
            tag: 'element'
          },
          null,
          point
        );
      }
      return;
    }
    const rect = metadata?.rect;
    if (!rect || rect.width < 1 || rect.height < 1) {
      failure = 'Nothing on the page answered for that spot.';
      return;
    }
    if (epoch === hoverEpoch) hovered = rect;
    await addShape(
      {
        kind: 'element',
        x: rect.x,
        y: rect.y,
        width: rect.width,
        height: rect.height,
        tag: elementTagFromSelector(metadata?.selector) ?? 'element'
      },
      metadata,
      point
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
      const targetOwnedId = options.getOwnedId() ?? 'local';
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
      const shot = capture ?? (await captureNow());
      const surface =
        layerSize.width > 0 && layerSize.height > 0
          ? layerSize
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
    setLayerSize(size: { width: number; height: number }) {
      layerSize = size;
    },
    send,
    dispose
  };
}

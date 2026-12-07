/**
 * Reports #native-chat-slot cutout bounds, floating occluders, and window drag rects
 * to Rust GPUIKit via a single rAF-coalesced ResizeObserver + MutationObserver.
 * Preserves setDragShield(active) so SplitSash drags never lose pointer capture over Chat.
 */

import {
  CHAT_OCCLUDER_SELECTOR,
  WINDOW_DRAG_REGION_SELECTOR,
  shouldSkipOccluderStyle,
  type SlotRect
} from './chatOcclusion';
import { focusNativeWebView, postHybridIpc } from './nativeHostIpc';

function toSlotRect(rect: DOMRect): SlotRect | null {
  if (rect.width <= 0 || rect.height <= 0) return null;
  return {
    x: Math.round(rect.left * 100) / 100,
    y: Math.round(rect.top * 100) / 100,
    width: Math.round(rect.width * 100) / 100,
    height: Math.round(rect.height * 100) / 100
  };
}

function collectRects(selector: string): SlotRect[] {
  const results: SlotRect[] = [];
  const bodyPointerEvents = document.body ? getComputedStyle(document.body).pointerEvents : '';
  const nodes = document.querySelectorAll<HTMLElement>(selector);
  for (const el of nodes) {
    const style = getComputedStyle(el);
    if (
      shouldSkipOccluderStyle({
        display: style.display,
        visibility: style.visibility,
        pointerEvents: style.pointerEvents,
        inlinePointerEvents: el.style.pointerEvents,
        bodyPointerEvents
      })
    ) {
      continue;
    }
    const rect = toSlotRect(el.getBoundingClientRect());
    if (rect) results.push(rect);
  }
  return results;
}

export interface NativeChatSlotBridge {
  setChatSlotElement: (el: HTMLElement | null) => void;
  setFilesSlotElement: (el: HTMLElement | null) => void;
  setDragShield: (active: boolean) => void;
  syncNow: () => void;
  dispose: () => void;
}

export function createNativeChatSlotBridge(): NativeChatSlotBridge {
  let slotEl: HTMLElement | null = null;
  let filesSlotEl: HTMLElement | null = null;
  let dragShield = false;
  let lastPayload = '';
  let rafId: number | null = null;
  let resizeObserver: ResizeObserver | null = null;
  let filesResizeObserver: ResizeObserver | null = null;
  let mutationObserver: MutationObserver | null = null;

  function emit(): void {
    const hole = slotEl ? toSlotRect(slotEl.getBoundingClientRect()) : null;
    const files_hole = filesSlotEl ? toSlotRect(filesSlotEl.getBoundingClientRect()) : null;
    const occluders = collectRects(CHAT_OCCLUDER_SELECTOR);
    if (dragShield && typeof window !== 'undefined') {
      occluders.push({ x: 0, y: 0, width: window.innerWidth, height: window.innerHeight });
    }
    const drag_rects = collectRects(WINDOW_DRAG_REGION_SELECTOR);
    const payload = JSON.stringify({ t: 'slot', hole, files_hole, occluders, drag_rects });
    if (payload === lastPayload) return;
    lastPayload = payload;
    if (typeof window !== 'undefined' && window.ipc?.postMessage) {
      window.ipc.postMessage(payload);
    }
  }

  function scheduleEmit(): void {
    if (rafId !== null) return;
    rafId = requestAnimationFrame(() => {
      rafId = null;
      emit();
    });
  }

  const onWindowResize = () => scheduleEmit();
  const onPointerDown = (event: PointerEvent) => {
    const target = event.target instanceof Element ? event.target : null;
    if (target?.closest(WINDOW_DRAG_REGION_SELECTOR)) return;
    focusNativeWebView();
  };

  if (typeof window !== 'undefined') {
    window.addEventListener('resize', onWindowResize);
    window.addEventListener('pointerdown', onPointerDown, true);
    mutationObserver = new MutationObserver(() => scheduleEmit());
    mutationObserver.observe(document.body, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ['style', 'class', 'hidden', 'data-state', 'data-occludes-chat', 'open']
    });
  }

  return {
    setChatSlotElement(el: HTMLElement | null) {
      if (slotEl === el) return;
      resizeObserver?.disconnect();
      resizeObserver = null;
      slotEl = el;
      if (el && typeof ResizeObserver !== 'undefined') {
        resizeObserver = new ResizeObserver(() => scheduleEmit());
        resizeObserver.observe(el);
      }
      emit();
    },
    setFilesSlotElement(el: HTMLElement | null) {
      if (filesSlotEl === el) return;
      filesResizeObserver?.disconnect();
      filesResizeObserver = null;
      filesSlotEl = el;
      if (el && typeof ResizeObserver !== 'undefined') {
        filesResizeObserver = new ResizeObserver(() => scheduleEmit());
        filesResizeObserver.observe(el);
      }
      emit();
    },
    setDragShield(active: boolean) {
      if (dragShield === active) return;
      dragShield = active;
      emit();
    },
    syncNow() {
      emit();
    },
    dispose() {
      if (rafId !== null) {
        cancelAnimationFrame(rafId);
        rafId = null;
      }
      resizeObserver?.disconnect();
      filesResizeObserver?.disconnect();
      mutationObserver?.disconnect();
      if (typeof window !== 'undefined') {
        window.removeEventListener('resize', onWindowResize);
        window.removeEventListener('pointerdown', onPointerDown, true);
      }
      postHybridIpc({ t: 'slot', hole: null, files_hole: null, occluders: [], drag_rects: [] });
    }
  };
}

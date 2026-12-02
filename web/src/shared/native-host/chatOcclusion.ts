export interface SlotRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export const OCCLUDES_CHAT_ATTRIBUTE = 'data-occludes-chat';
export const WINDOW_DRAG_REGION_ATTRIBUTE = 'data-window-drag-region';

export const CHAT_OCCLUDER_SELECTOR = [
  '[data-occludes-chat]',
  '[role="dialog"]',
  '[role="alertdialog"]',
  '[role="menu"]',
  '[role="listbox"]',
  '[data-bits-floating-content-wrapper]',
  '[data-popover-content]'
].join(',');

export const WINDOW_DRAG_REGION_SELECTOR = '[data-window-drag-region]';

export interface OccluderStyleState {
  display: string;
  visibility: string;
  pointerEvents: string;
  inlinePointerEvents: string;
  bodyPointerEvents: string;
}

/**
 * Exclude hidden or non-interactive elements from native GPUI occluder rects, while preserving
 * `[data-occludes-chat]` elements when `bits-ui` temporarily sets `document.body.style.pointerEvents = 'none'`.
 */
export function shouldSkipOccluderStyle(style: OccluderStyleState): boolean {
  if (style.display === 'none' || style.visibility === 'hidden') return true;
  if (style.pointerEvents === 'none') {
    if (style.bodyPointerEvents === 'none') {
      return style.inlinePointerEvents === 'none';
    }
    return true;
  }
  return false;
}

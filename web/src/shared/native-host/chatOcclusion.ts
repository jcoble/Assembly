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

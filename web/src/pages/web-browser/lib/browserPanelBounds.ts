/**
 * browserPanelBounds.ts — turning the panel's own rectangle into the bounds the
 * native browser view is given.
 *
 * PURE: no DOM, no backend call. The measuring happens in the component; the
 * arithmetic happens here so it can be tested without a window.
 */
import {
  browserBoundsEqual,
  clampBrowserFloatingBounds,
  type BrowserWindowSize
} from '../model/webBrowserBounds.ts';
import type { BrowserFloatingBounds } from '../model/webBrowserTypes.ts';

export type PanelRect = BrowserFloatingBounds;

export const HOST_MIN_SIZE = { minWidth: 1, minHeight: 1 } as const;

export function boundsForHost(rect: PanelRect, window: BrowserWindowSize): BrowserFloatingBounds {
  return clampBrowserFloatingBounds(rect, window, HOST_MIN_SIZE);
}

export type HostPlacement =
  | { kind: 'hidden' }
  | { kind: 'bounds'; bounds: BrowserFloatingBounds };

export const HIDDEN_PLACEMENT: HostPlacement = { kind: 'hidden' };

export function samePlacement(a: HostPlacement, b: HostPlacement): boolean {
  if (a.kind !== b.kind) return false;
  if (a.kind !== 'bounds' || b.kind !== 'bounds') return true;
  return browserBoundsEqual(a.bounds, b.bounds);
}

export function usableHostRect(rect: PanelRect | null): rect is PanelRect {
  return Boolean(
    rect &&
      Number.isFinite(rect.x) &&
      Number.isFinite(rect.y) &&
      rect.width >= 1 &&
      rect.height >= 1
  );
}

export function popupCoversPage(popups: readonly PanelRect[], page: PanelRect | null): boolean {
  if (!page) return popups.length > 0;
  return popups.some(
    (p) =>
      p.width > 0 &&
      p.height > 0 &&
      p.x < page.x + page.width &&
      p.x + p.width > page.x &&
      p.y < page.y + page.height &&
      p.y + p.height > page.y
  );
}

export function hostRectFitsPanel(
  rect: PanelRect,
  tools: PanelRect,
  center: PanelRect
): boolean {
  const slop = 1;
  return (
    rect.x >= tools.x - slop &&
    rect.y >= tools.y - slop &&
    rect.x + rect.width <= tools.x + tools.width + slop &&
    rect.y + rect.height <= tools.y + tools.height + slop &&
    rect.x >= center.x + center.width - slop
  );
}

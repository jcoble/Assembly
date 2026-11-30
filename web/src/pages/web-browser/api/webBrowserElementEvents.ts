/**
 * webBrowserElementEvents.ts — receiving picked elements from the embedded browser.
 *
 * Subscription registry stays clean and side-effect-free until the native
 * browser host publishes element-selected events over the socket/IPC bridge.
 */
import type { BrowserRect } from '../model/webBrowserTypes.ts';

export const BROWSER_ELEMENT_SELECTED_EVENT = 'browser-element-selected';

export type BrowserPickerStatus = 'selected' | 'unavailable';

export interface BrowserElementSelectedEvent {
  workspaceId: string;
  tabId: string;
  generation: number;
  status: BrowserPickerStatus;
  reason: string | null;
  url: string | null;
  title: string | null;
  selector: string | null;
  accessibleName: string | null;
  textSnippet: string | null;
  rect: BrowserRect | null;
  classes: string[];
  classCount: number;
  sourceHash: string;
}

export type UnsubscribeFromBrowserElements = () => void;

const browserElementSubscribers = new Set<(event: BrowserElementSelectedEvent) => void>();

export async function listenToBrowserElementSelected(
  handler: (event: BrowserElementSelectedEvent) => void
): Promise<UnsubscribeFromBrowserElements> {
  browserElementSubscribers.add(handler);
  return () => {
    browserElementSubscribers.delete(handler);
  };
}

export function dispatchBrowserElementSelected(event: BrowserElementSelectedEvent): void {
  for (const subscriber of browserElementSubscribers) {
    subscriber(event);
  }
}

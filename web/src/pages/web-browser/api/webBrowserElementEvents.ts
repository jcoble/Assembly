/**
 * webBrowserElementEvents.ts — receiving picked elements from the native embedded browser host.
 */
import { subscribeBrowserHostEvents } from '@/shared/native-host';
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
let stopNativeElementBridge: (() => void) | null = null;

function parseRect(raw: unknown): BrowserRect | null {
  if (!raw || typeof raw !== 'object') return null;
  const candidate = raw as Record<string, unknown>;
  if (
    typeof candidate.x !== 'number' ||
    typeof candidate.y !== 'number' ||
    typeof candidate.width !== 'number' ||
    typeof candidate.height !== 'number'
  ) {
    return null;
  }
  return {
    x: candidate.x,
    y: candidate.y,
    width: candidate.width,
    height: candidate.height
  };
}

function parseElementEvent(raw: Record<string, unknown>): BrowserElementSelectedEvent | null {
  if (
    typeof raw.workspaceId !== 'string' ||
    typeof raw.tabId !== 'string' ||
    typeof raw.generation !== 'number' ||
    (raw.status !== 'selected' && raw.status !== 'unavailable')
  ) {
    return null;
  }
  const classes = Array.isArray(raw.classes)
    ? raw.classes.filter((item): item is string => typeof item === 'string')
    : [];
  return {
    workspaceId: raw.workspaceId,
    tabId: raw.tabId,
    generation: raw.generation,
    status: raw.status,
    reason: typeof raw.reason === 'string' ? raw.reason : null,
    url: typeof raw.url === 'string' ? raw.url : null,
    title: typeof raw.title === 'string' ? raw.title : null,
    selector: typeof raw.selector === 'string' ? raw.selector : null,
    accessibleName: typeof raw.accessibleName === 'string' ? raw.accessibleName : null,
    textSnippet: typeof raw.textSnippet === 'string' ? raw.textSnippet : null,
    rect: parseRect(raw.rect),
    classes,
    classCount: typeof raw.classCount === 'number' ? raw.classCount : classes.length,
    sourceHash: typeof raw.sourceHash === 'string' ? raw.sourceHash : ''
  };
}

function syncNativeElementBridge(): void {
  if (browserElementSubscribers.size === 0) {
    stopNativeElementBridge?.();
    stopNativeElementBridge = null;
    return;
  }
  if (stopNativeElementBridge) return;
  stopNativeElementBridge = subscribeBrowserHostEvents((incoming) => {
    if (incoming.type !== 'browserElementSelected') return;
    const parsed = parseElementEvent(incoming.event);
    if (!parsed) return;
    dispatchBrowserElementSelected(parsed);
  });
}

export async function listenToBrowserElementSelected(
  handler: (event: BrowserElementSelectedEvent) => void
): Promise<UnsubscribeFromBrowserElements> {
  browserElementSubscribers.add(handler);
  syncNativeElementBridge();
  return () => {
    browserElementSubscribers.delete(handler);
    syncNativeElementBridge();
  };
}

export function dispatchBrowserElementSelected(event: BrowserElementSelectedEvent): void {
  for (const subscriber of browserElementSubscribers) {
    subscriber(event);
  }
}

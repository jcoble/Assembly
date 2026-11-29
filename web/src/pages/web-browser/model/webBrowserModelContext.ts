import { createInMemoryBrowserBackend } from '../api/webBrowserInMemoryBackend.ts';
import { normalizeBrowserUrl } from '../lib/normalizeBrowserUrl.ts';
import { isExactBrowserTarget } from './webBrowserAnnotations.ts';
import { BrowserModelError, describeBrowserError } from './webBrowserFeedbackStaging.ts';
import {
  createBrowserWorkspace,
  type BrowserBackend,
  type BrowserBackendResult,
  type BrowserBackendTarget,
  type BrowserModelContext,
  type BrowserTabState,
  type BrowserWorkspaceState
} from './webBrowserTypes.ts';

let idSequence = 0;
const defaultWorkspace = createBrowserWorkspace();
const defaultBackend = createInMemoryBrowserBackend();
const defaultContext: BrowserModelContext = {
  workspace: defaultWorkspace,
  backend: defaultBackend,
  now: () => new Date().toISOString(),
  createId: (kind) => {
    idSequence += 1;
    return `browser-${kind}-${idSequence}`;
  }
};

export function isWorkspace(value: unknown): value is BrowserWorkspaceState {
  return Boolean(
    value &&
      typeof value === 'object' &&
      'tabs' in value &&
      'tabOrder' in value &&
      'activeTabId' in value &&
      'workspaceId' in value
  );
}

export function isContext(value: unknown): value is BrowserModelContext {
  return Boolean(
    value &&
      typeof value === 'object' &&
      'workspace' in value &&
      isWorkspace((value as { workspace?: unknown }).workspace)
  );
}

export function isBackend(value: unknown): value is BrowserBackend {
  return Boolean(
    value &&
      typeof value === 'object' &&
      typeof (value as BrowserBackend).create_browser_tab === 'function'
  );
}

export function contextFor(value?: unknown, secondary?: unknown): BrowserModelContext {
  if (isContext(value)) return value;
  if (isWorkspace(value)) {
    return {
      ...defaultContext,
      workspace: value,
      backend: isBackend(secondary) ? secondary : defaultContext.backend
    };
  }
  if (isBackend(value)) return { ...defaultContext, backend: value };
  return defaultContext;
}

export function idFor(
  context: BrowserModelContext,
  kind: 'tab' | 'feedback' | 'attachment'
): string {
  if (context.createId) return context.createId(kind);
  idSequence += 1;
  return `browser-${kind}-${idSequence}`;
}

export function bumpIdSequenceFromTabId(tabId: string): void {
  idSequence = Math.max(idSequence, Number(tabId.match(/^browser-tab-(\d+)$/)?.[1] ?? 0));
}

export function nowFor(context: BrowserModelContext, explicit?: string): string {
  return explicit?.trim() || context.now?.() || new Date().toISOString();
}

async function reportAsyncBackendError<T>(
  result: Promise<T>,
  onAsyncError?: (error: unknown) => void,
  isCurrent: () => boolean = () => true
): Promise<void> {
  try {
    await result;
  } catch (error) {
    if (!isCurrent()) return;
    onAsyncError?.(error);
  }
}

export function callBackend<T>(
  _context: BrowserModelContext,
  call: () => BrowserBackendResult<T>,
  onAsyncError?: (error: unknown) => void,
  isCurrent?: () => boolean
): BrowserBackendResult<T> | undefined {
  try {
    const result = call();
    if (result instanceof Promise) {
      void reportAsyncBackendError(result, onAsyncError, isCurrent);
    }
    return result;
  } catch (error) {
    onAsyncError?.(error);
    return undefined;
  }
}

export function ensureSafeBrowserUrl(value: string): string {
  const normalized = normalizeBrowserUrl(value);
  if (!normalized) throw new BrowserModelError('Enter an http, https, or file address');
  const parsed = new URL(normalized);
  if (!['http:', 'https:', 'file:'].includes(parsed.protocol)) {
    throw new BrowserModelError('Only http, https, and file addresses are supported');
  }
  return parsed.toString();
}

export function activeTab(context: BrowserModelContext): BrowserTabState | null {
  const { workspace } = context;
  return workspace.activeTabId ? workspace.tabs[workspace.activeTabId] ?? null : null;
}

export function backendTarget(tab: BrowserTabState): BrowserBackendTarget {
  return { workspaceId: tab.workspaceId, tabId: tab.id, generation: tab.generation };
}

export function isCurrentBackendTarget(
  context: BrowserModelContext,
  target: BrowserBackendTarget
): boolean {
  const tab = context.workspace.tabs[target.tabId];
  return Boolean(tab && isExactBrowserTarget(target, tab.workspaceId, tab.id, tab.generation));
}

export function isCurrentBrowserWorkspace(
  context: BrowserModelContext,
  workspaceId: string
): boolean {
  return context.workspace.workspaceId === workspaceId;
}

export function setWorkspaceError(context: BrowserModelContext, error: unknown): void {
  context.workspace.error = describeBrowserError(error);
}

export function updateActiveGeneration(
  context: BrowserModelContext,
  tab: BrowserTabState | null
): void {
  context.workspace.activeGeneration = tab?.generation ?? 0;
}

export function parseWorkspaceAndInput<T>(
  first: unknown,
  second: unknown,
  fallback: T
): { context: BrowserModelContext; input: T } {
  if (isContext(first)) return { context: first, input: (second as T | undefined) ?? fallback };
  if (isWorkspace(first)) {
    return { context: contextFor(first, second), input: (second as T | undefined) ?? fallback };
  }
  return { context: contextFor(), input: (first as T | undefined) ?? fallback };
}

export function localFileTitle(url: URL): string {
  const encodedName = url.pathname.split('/').pop() ?? '';
  try {
    return decodeURIComponent(encodedName);
  } catch {
    return encodedName;
  }
}

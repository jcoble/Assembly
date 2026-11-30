/**
 * Cross-panel "open this file in the editor" fan-out bus.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/openFileBus.ts`.
 */

import type { WorkbenchTarget } from '@/shared/routing';

export interface OpenFileRequest {
  path: string;
  target?: WorkbenchTarget | null;
  projectRoot?: string;
  readOnly?: boolean;
  preview?: boolean;
  pin?: boolean;
  line?: number;
  column?: number;
}

type Listener = (request: OpenFileRequest) => void;

const listeners = new Set<Listener>();
let pending: OpenFileRequest | null = null;
let unavailableRoot: string | null = null;

export function setUnavailableOpenFileRoot(root: string | null): void {
  unavailableRoot = root?.trim().replace(/\/+$/, '') || null;
}

export function resolveConversationFilePath(path: string, sessionCwd: string): string {
  const candidate = path.trim();
  if (candidate.startsWith('/') || candidate.startsWith('~')) return candidate;
  return `${sessionCwd.replace(/\/+$/, '')}/${candidate.replace(/^\.\//, '')}`;
}

export function requestOpenFile(request: OpenFileRequest): void {
  if (
    unavailableRoot &&
    (request.path === unavailableRoot || request.path.startsWith(`${unavailableRoot}/`))
  ) {
    return;
  }
  if (listeners.size === 0) {
    pending = request;
    return;
  }
  for (const listener of listeners) listener(request);
}

/** Subscribe; returns unsubscribe. A parked request is delivered immediately. */
export function onOpenFile(listener: Listener): () => void {
  listeners.add(listener);
  if (pending) {
    const request = pending;
    pending = null;
    listener(request);
  }
  return () => {
    listeners.delete(listener);
  };
}

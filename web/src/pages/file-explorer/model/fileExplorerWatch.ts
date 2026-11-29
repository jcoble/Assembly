/**
 * Live file-tree push watcher boundary for `pages/file-explorer/`.
 *
 * `.NET` does not expose a live filesystem watch push stream yet, so attempting to
 * subscribe invokes the typed `backendGap('files', 'watchPushStream', ...)` boundary.
 * Callers catch `BackendGapError` and refresh on own writes, `workbenchSignalsStore.fileTreeRevision`,
 * and panel activation instead (zero polling).
 */

import { BackendGapError } from '@/shared/api';
import { subscribeExplorerWatchPushStream } from '../api/fileExplorerSocket';

export async function watchExplorerFileTree(
  root: string,
  signal: AbortSignal
): Promise<{ supported: boolean }> {
  if (signal.aborted || !root) return { supported: false };
  try {
    await subscribeExplorerWatchPushStream(root);
    return { supported: true };
  } catch (error) {
    if (error instanceof BackendGapError) {
      return { supported: false };
    }
    if (signal.aborted) return { supported: false };
    throw error;
  }
}

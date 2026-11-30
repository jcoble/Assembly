/**
 * Lazy directory loader for the File Explorer (`pages/file-explorer/`).
 *
 * Activation resolves `files/owner` and lists only the checkout root. Expanding a
 * directory lists only that directory, and collapsing releases its descendants.
 * Every read is scoped to an `AbortController` so rapid session switches or unmounts
 * cancel superseded backend work cleanly.
 */

import { isSocketAbort } from '@/shared/api';
import { workbenchTargetKey, type WorkbenchTarget } from '@/shared/routing';
import { fetchExplorerOwnership, listExplorerDirectory } from '../api/fileExplorerSocket';
import {
  applyExplorerDirectoryResult,
  beginFileExplorerScan,
  canonicalExplorerPath,
  discardExplorerDirectory,
  endFileExplorerScan,
  explorerRelativeDir,
  failFileExplorerScan,
  fileExplorerScanGeneration,
  fileExplorerState,
  isExplorerDirectoryPresent,
  isExplorerPathAtOrBelow,
  loadedExplorerDirectories,
  loadedExplorerDirectoryDepth,
  markFileExplorerCheckoutDeleted,
  resetFileExplorer,
  setFileExplorerError,
  setFileExplorerOwnership
} from './fileExplorerStore.svelte';

const directoryControllers = new Map<string, AbortController>();
let activeExplorerSignal: AbortSignal | undefined;

function cancelDirectoryRequests(atOrBelow?: string): void {
  for (const [path, controller] of directoryControllers) {
    if (atOrBelow && !isExplorerPathAtOrBelow(path, atOrBelow)) continue;
    directoryControllers.delete(path);
    controller.abort();
  }
}

function isCurrentDirectoryRequest(
  directory: string,
  root: string,
  generation: number,
  controller: AbortController
): boolean {
  return (
    directoryControllers.get(directory) === controller &&
    fileExplorerScanGeneration() === generation &&
    canonicalExplorerPath(fileExplorerState.root ?? '') === root &&
    isExplorerDirectoryPresent(directory)
  );
}

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function checkoutWasDeleted(message: string): boolean {
  const normalized = message.toLowerCase();
  return (
    normalized.includes('no such file or directory') ||
    normalized.includes('could not find a part of the path') ||
    normalized.includes('directorynotfound') ||
    normalized.includes('checkout') && normalized.includes('missing')
  );
}

function createLinkedController(parent?: AbortSignal): {
  controller: AbortController;
  cleanup: () => void;
} {
  const controller = new AbortController();
  if (!parent) return { controller, cleanup: () => {} };
  if (parent.aborted) {
    controller.abort();
    return { controller, cleanup: () => {} };
  }
  const onAbort = () => controller.abort();
  parent.addEventListener('abort', onAbort, { once: true });
  return {
    controller,
    cleanup: () => parent.removeEventListener('abort', onAbort)
  };
}

export async function loadExplorerDirectory(
  directory: string,
  depth: number,
  signal?: AbortSignal
): Promise<boolean> {
  const ownerSignal = signal ?? activeExplorerSignal;
  if (ownerSignal?.aborted) return false;
  const target = fileExplorerState.target;
  const root = canonicalExplorerPath(fileExplorerState.root ?? '');
  const dirFull = canonicalExplorerPath(directory);
  if (!target || !root || !dirFull) return false;

  const generation = fileExplorerScanGeneration();
  directoryControllers.get(dirFull)?.abort();
  const { controller, cleanup } = createLinkedController(ownerSignal);
  directoryControllers.set(dirFull, controller);
  setFileExplorerError(null);

  try {
    const relDir = explorerRelativeDir(root, dirFull);
    const result = await listExplorerDirectory({
      target,
      dir: relDir,
      includeExcluded: fileExplorerState.includeExcluded,
      expectedOwner: fileExplorerState.ownership,
      signal: controller.signal
    });
    if (controller.signal.aborted || ownerSignal?.aborted) return false;
    if (!isCurrentDirectoryRequest(dirFull, root, generation, controller)) return false;
    applyExplorerDirectoryResult(dirFull, depth, result.entries);
    return true;
  } catch (error) {
    if (controller.signal.aborted || ownerSignal?.aborted || isSocketAbort(error)) return false;
    if (!isCurrentDirectoryRequest(dirFull, root, generation, controller)) return false;
    const detail = describeError(error);
    const message = `Could not list this folder: ${detail}`;
    if (dirFull === root && checkoutWasDeleted(detail)) {
      failFileExplorerScan('This session\u2019s checkout/worktree no longer exists.', 'checkout-deleted');
    } else if (dirFull === root) {
      failFileExplorerScan(message);
    } else {
      setFileExplorerError(message);
    }
    return false;
  } finally {
    cleanup();
    if (directoryControllers.get(dirFull) === controller) {
      directoryControllers.delete(dirFull);
    }
  }
}

/** Load the root and each missing ancestor directory on the path to `path`, in order. */
export async function revealExplorerPath(path: string, signal?: AbortSignal): Promise<string[]> {
  const ownerSignal = signal ?? activeExplorerSignal;
  if (ownerSignal?.aborted) return [];
  const root = canonicalExplorerPath(fileExplorerState.root ?? '');
  const target = canonicalExplorerPath(path);
  if (!root || !target || !isExplorerPathAtOrBelow(target, root) || target === root) return [];
  const generation = fileExplorerScanGeneration();

  const relative = target.slice(root.length).replace(/^\/+/, '');
  const components = relative.split('/').filter(Boolean).slice(0, -1);
  const directories: string[] = [];
  let directory = root;
  for (const component of components) {
    directory = `${directory}/${component}`;
    directories.push(directory);
  }

  const loaded: string[] = [];
  for (const [index, candidate] of [root, ...directories].entries()) {
    if (ownerSignal?.aborted) break;
    if (
      generation !== fileExplorerScanGeneration() ||
      canonicalExplorerPath(fileExplorerState.root ?? '') !== root
    ) {
      break;
    }
    if (
      loadedExplorerDirectoryDepth(candidate) === null &&
      !(await loadExplorerDirectory(candidate, index, ownerSignal))
    ) {
      break;
    }
    if (candidate !== root) loaded.push(candidate);
  }
  return loaded;
}

export function unloadExplorerDirectory(directory: string): void {
  const target = canonicalExplorerPath(directory);
  cancelDirectoryRequests(target);
  discardExplorerDirectory(target);
}

export async function scanExplorerRoot(
  target: WorkbenchTarget,
  fallbackRoot: string,
  signal?: AbortSignal
): Promise<void> {
  const ownerSignal = signal ?? activeExplorerSignal;
  if (ownerSignal?.aborted) return;
  const targetKey = workbenchTargetKey(target);
  const initialRoot = canonicalExplorerPath(fallbackRoot);
  cancelDirectoryRequests();
  resetFileExplorer();
  beginFileExplorerScan(target, targetKey, initialRoot || '/');
  const generation = fileExplorerScanGeneration();

  try {
    let resolvedRoot = initialRoot;
    try {
      const ownership = await fetchExplorerOwnership(target, ownerSignal);
      if (ownerSignal?.aborted || fileExplorerScanGeneration() !== generation) return;
      setFileExplorerOwnership(ownership);
      if (ownership.checkoutRoot) {
        resolvedRoot = canonicalExplorerPath(ownership.checkoutRoot);
      }
    } catch (ownerError) {
      if (ownerSignal?.aborted || isSocketAbort(ownerError)) return;
      if (fileExplorerScanGeneration() !== generation) return;
      const detail = describeError(ownerError);
      if (checkoutWasDeleted(detail)) {
        failFileExplorerScan(
          'This session\u2019s checkout/worktree no longer exists.',
          'checkout-deleted'
        );
        return;
      }
      if (!resolvedRoot) {
        failFileExplorerScan(`Could not open this folder: ${detail}`);
        return;
      }
    }

    if (!resolvedRoot) {
      failFileExplorerScan('This session has no project folder yet.');
      return;
    }
    fileExplorerState.root = resolvedRoot;
    await loadExplorerDirectory(resolvedRoot, 0, ownerSignal);
  } finally {
    if (fileExplorerScanGeneration() === generation) endFileExplorerScan();
  }
}

export function activateFileExplorer(
  target: WorkbenchTarget | null,
  fallbackRoot: string,
  checkoutDeleted = false,
  signal?: AbortSignal
): void {
  activeExplorerSignal = signal;
  if (!target || signal?.aborted) {
    cancelDirectoryRequests();
    if (checkoutDeleted) markFileExplorerCheckoutDeleted();
    else resetFileExplorer();
    return;
  }
  const targetKey = workbenchTargetKey(target);
  if (
    fileExplorerState.activated &&
    fileExplorerState.targetKey === targetKey &&
    fileExplorerState.error === null
  ) {
    return;
  }
  void scanExplorerRoot(target, fallbackRoot, signal);
}

export function refreshFileExplorer(): void {
  if (activeExplorerSignal?.aborted) return;
  const directories = loadedExplorerDirectories();
  if (directories.length === 0 && fileExplorerState.root) {
    void loadExplorerDirectory(fileExplorerState.root, 0, activeExplorerSignal);
    return;
  }
  for (const directory of directories) {
    void loadExplorerDirectory(directory.path, directory.depth, activeExplorerSignal);
  }
}

export function refreshExplorerChangedPaths(paths: readonly string[]): void {
  const root = canonicalExplorerPath(fileExplorerState.root ?? '');
  if (!root) return;
  const directories = new Map(
    loadedExplorerDirectories().map(({ path, depth }) => [canonicalExplorerPath(path), depth])
  );
  const refreshTargets = new Map<string, number>();
  for (const path of paths) {
    let target = canonicalExplorerPath(path);
    while (isExplorerPathAtOrBelow(target, root)) {
      const depth = directories.get(target);
      if (depth !== undefined) {
        refreshTargets.set(target, depth);
        break;
      }
      if (target === root) break;
      const cut = target.lastIndexOf('/');
      target = cut <= 0 ? root : target.slice(0, cut);
    }
  }
  for (const [directory, depth] of refreshTargets) {
    void loadExplorerDirectory(directory, depth, activeExplorerSignal);
  }
}

export function refreshExplorerChangedPath(path: string): void {
  refreshExplorerChangedPaths([path]);
}

export function stopFileExplorerScan(ownerSignal?: AbortSignal): void {
  if (ownerSignal && activeExplorerSignal !== ownerSignal) return;
  cancelDirectoryRequests();
  activeExplorerSignal = undefined;
  endFileExplorerScan();
}

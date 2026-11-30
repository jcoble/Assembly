/**
 * State for the lazy File Explorer (`pages/file-explorer/`).
 *
 * Root listing contains only top-level entries. Expanding a folder loads its
 * immediate children; collapsing it drops descendants again.
 */

import type { FileEntryDto, FileOwnershipDto } from '@/shared/api';
import { encodeRemoteWorkspacePath, parseRemoteWorkspacePath } from '@/shared/lib';
import type { WorkbenchTarget } from '@/shared/routing';

export interface ExplorerTreeNode {
  /** Full canonical path (for display/copy/history matching). */
  path: string;
  /** Checkout-relative path passed directly to `.NET` `files/*` RPCs (e.g. `src/index.ts`). */
  relativePath: string;
  name: string;
  isDirectory: boolean;
  excluded: boolean;
  parentPath: string;
  depth: number;
  childCount: number;
  ignored: boolean;
}

export const fileExplorerState = $state<{
  target: WorkbenchTarget | null;
  targetKey: string;
  ownership: FileOwnershipDto | null;
  root: string | null;
  activated: boolean;
  query: string;
  scrollTop: number;
  viewportHeight: number;
  selectedPath: string | null;
  includeExcluded: boolean;
  scanning: boolean;
  error: string | null;
  unavailable: 'checkout-deleted' | null;
  lastScanFinishedAt: number | null;
  filterFocusRequest: number;
  filterFocusPending: boolean;
}>({
  target: null,
  targetKey: '',
  ownership: null,
  root: null,
  activated: false,
  query: '',
  scrollTop: 0,
  viewportHeight: 0,
  selectedPath: null,
  includeExcluded: false,
  scanning: false,
  error: null,
  unavailable: null,
  lastScanFinishedAt: null,
  filterFocusRequest: 0,
  filterFocusPending: false
});

let treeNodes = $state.raw<ExplorerTreeNode[]>([]);
const loadedDirectoryDepths = new Map<string, number>();
let scanGeneration = 0;

export function requestFileExplorerFilterFocus(): void {
  fileExplorerState.filterFocusRequest += 1;
  fileExplorerState.filterFocusPending = true;
}

export function consumeFileExplorerFilterFocus(): void {
  fileExplorerState.filterFocusPending = false;
}

export function canonicalExplorerPath(path: string): string {
  const remote = parseRemoteWorkspacePath(path);
  if (remote) return encodeRemoteWorkspacePath(remote.machine, canonicalExplorerPath(remote.path));
  const value = path.trim().replaceAll('\\', '/');
  if (!value) return '';

  const absolute = value.startsWith('/');
  const parts: string[] = [];
  for (const part of value.split('/')) {
    if (!part || part === '.') continue;
    if (part === '..') {
      if (parts.length > 0 && parts[parts.length - 1] !== '..') parts.pop();
      else if (!absolute) parts.push(part);
      continue;
    }
    parts.push(part);
  }
  const joined = parts.join('/');
  if (!joined) return absolute ? '/' : '.';
  return absolute ? `/${joined}` : joined;
}

/** Converts a full display path under `root` to the checkout-relative path `.NET` expects. */
export function explorerRelativeDir(root: string, path: string): string {
  const normRoot = canonicalExplorerPath(root).replace(/\/+$/, '');
  const normPath = canonicalExplorerPath(path).replace(/\/+$/, '');
  if (!normRoot || normPath === normRoot) return '';
  const prefix = `${normRoot}/`;
  return normPath.startsWith(prefix) ? normPath.slice(prefix.length) : normPath.replace(/^\/+/, '');
}

/** Joins checkout `root` and `.NET` relative entry path into one canonical display path. */
export function explorerFullPath(root: string, relativePath: string): string {
  const normRoot = canonicalExplorerPath(root).replace(/\/+$/, '');
  const rel = relativePath.replace(/^\/+/, '');
  if (!rel) return normRoot;
  return normRoot ? canonicalExplorerPath(`${normRoot}/${rel}`) : canonicalExplorerPath(rel);
}

export function fileExplorerScanGeneration(): number {
  return scanGeneration;
}

export function fileExplorerNodes(): ExplorerTreeNode[] {
  return treeNodes;
}

export function loadedExplorerDirectoryDepth(path: string): number | null {
  return loadedDirectoryDepths.get(canonicalExplorerPath(path)) ?? null;
}

export function loadedExplorerDirectories(): Array<{ path: string; depth: number }> {
  return [...loadedDirectoryDepths].map(([path, depth]) => ({ path, depth }));
}

export function isExplorerPathAtOrBelow(path: string, directory: string): boolean {
  const target = canonicalExplorerPath(directory);
  const candidate = canonicalExplorerPath(path);
  if (target === '.') return !candidate.startsWith('/');
  return candidate === target || candidate.startsWith(`${target.replace(/\/+$/, '')}/`);
}

export function isExplorerDirectoryPresent(path: string): boolean {
  const target = canonicalExplorerPath(path);
  return (
    target === fileExplorerState.root ||
    treeNodes.some((node) => node.path === target && node.isDirectory)
  );
}

export function resetFileExplorer(): void {
  scanGeneration += 1;
  treeNodes = [];
  loadedDirectoryDepths.clear();
  fileExplorerState.target = null;
  fileExplorerState.targetKey = '';
  fileExplorerState.ownership = null;
  fileExplorerState.root = null;
  fileExplorerState.activated = false;
  fileExplorerState.query = '';
  fileExplorerState.scrollTop = 0;
  fileExplorerState.selectedPath = null;
  fileExplorerState.includeExcluded = false;
  fileExplorerState.scanning = false;
  fileExplorerState.error = null;
  fileExplorerState.unavailable = null;
  fileExplorerState.lastScanFinishedAt = null;
}

export function beginFileExplorerScan(
  target: WorkbenchTarget,
  targetKey: string,
  root: string
): void {
  scanGeneration += 1;
  fileExplorerState.target = target;
  fileExplorerState.targetKey = targetKey;
  fileExplorerState.root = canonicalExplorerPath(root);
  fileExplorerState.activated = true;
  fileExplorerState.scanning = true;
  fileExplorerState.error = null;
  fileExplorerState.unavailable = null;
}

export function setFileExplorerOwnership(ownership: FileOwnershipDto | null): void {
  fileExplorerState.ownership = ownership;
  if (ownership?.checkoutRoot) {
    fileExplorerState.root = canonicalExplorerPath(ownership.checkoutRoot);
  }
}

export function applyExplorerDirectoryResult(
  directory: string,
  depth: number,
  entries: readonly FileEntryDto[]
): void {
  const root = canonicalExplorerPath(fileExplorerState.root ?? directory);
  const target = canonicalExplorerPath(directory);
  const normalizedEntries = entries.map((entry) => {
    const rel = entry.path.replace(/^\/+/, '');
    const fullPath = explorerFullPath(root, rel);
    return { ...entry, relativePath: rel, path: fullPath };
  });

  const previousChildren = treeNodes.filter((node) => node.parentPath === target);
  const nextByPath = new Map(normalizedEntries.map((entry) => [entry.path, entry]));
  const removedPaths = previousChildren
    .filter((node) => {
      const next = nextByPath.get(node.path);
      return !next || next.isDirectory !== node.isDirectory;
    })
    .map((node) => node.path);

  const retained = treeNodes.filter(
    (node) =>
      node.parentPath !== target &&
      !removedPaths.some((removedPath) => isExplorerPathAtOrBelow(node.path, removedPath))
  );
  const previousByPath = new Map(previousChildren.map((node) => [node.path, node]));
  const children = normalizedEntries.map<ExplorerTreeNode>((entry) => {
    const previous = previousByPath.get(entry.path);
    return {
      path: entry.path,
      relativePath: entry.relativePath,
      name: entry.name,
      isDirectory: entry.isDirectory,
      excluded: entry.excluded,
      parentPath: target,
      depth,
      childCount: previous?.isDirectory === entry.isDirectory ? previous.childCount : 0,
      ignored: entry.excluded
    };
  });

  treeNodes = [...retained, ...children].map((node) =>
    node.path === target ? { ...node, childCount: normalizedEntries.length } : node
  );

  for (const loadedPath of [...loadedDirectoryDepths.keys()]) {
    if (removedPaths.some((removedPath) => isExplorerPathAtOrBelow(loadedPath, removedPath))) {
      loadedDirectoryDepths.delete(loadedPath);
    }
  }
  loadedDirectoryDepths.set(target, depth);
  fileExplorerState.error = null;
  fileExplorerState.lastScanFinishedAt = Date.now();
  if (
    fileExplorerState.selectedPath &&
    !treeNodes.some((node) => node.path === fileExplorerState.selectedPath)
  ) {
    fileExplorerState.selectedPath = null;
  }
}

export function discardExplorerDirectory(directory: string): void {
  const target = canonicalExplorerPath(directory);
  treeNodes = treeNodes.filter(
    (node) => !isExplorerPathAtOrBelow(node.path, target) || node.path === target
  );
  for (const loadedPath of [...loadedDirectoryDepths.keys()]) {
    if (isExplorerPathAtOrBelow(loadedPath, target)) loadedDirectoryDepths.delete(loadedPath);
  }
  if (
    fileExplorerState.selectedPath &&
    !treeNodes.some((node) => node.path === fileExplorerState.selectedPath)
  ) {
    fileExplorerState.selectedPath = null;
  }
}

export function failFileExplorerScan(
  message: string,
  unavailable: 'checkout-deleted' | null = null
): void {
  treeNodes = [];
  loadedDirectoryDepths.clear();
  fileExplorerState.error = message;
  fileExplorerState.unavailable = unavailable;
}

export function markFileExplorerCheckoutDeleted(): void {
  resetFileExplorer();
  fileExplorerState.activated = true;
  fileExplorerState.error = 'This session\u2019s checkout/worktree no longer exists.';
  fileExplorerState.unavailable = 'checkout-deleted';
}

export function setFileExplorerError(message: string | null): void {
  fileExplorerState.error = message;
}

export function endFileExplorerScan(): void {
  fileExplorerState.scanning = false;
}

export function selectExplorerPath(path: string | null): void {
  fileExplorerState.selectedPath = path;
}

export function setExplorerIncludeExcluded(includeExcluded: boolean): void {
  fileExplorerState.includeExcluded = includeExcluded;
}

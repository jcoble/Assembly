/**
 * Pure sorting, filtering, expansion, reveal, and virtualized viewport math
 * for the File Explorer (`pages/file-explorer/`).
 * Combines `fileTreeModel.ts` and `explorerTree.ts` from `mac-command-bar`.
 */

import type { ExplorerTreeNode } from './fileExplorerStore.svelte';

export type FileTreeNode = ExplorerTreeNode;

export const FILE_TREE_ROW_HEIGHT = 28;
export const FILE_TREE_OVERSCAN_ROWS = 8;
export const FILE_TREE_FALLBACK_VIEWPORT_HEIGHT = 420;

export interface FileTreeWindow<T extends FileTreeNode = FileTreeNode> {
  nodes: T[];
  startIndex: number;
  endIndex: number;
  topSpacerHeight: number;
  bottomSpacerHeight: number;
  totalHeight: number;
}

export function compareFileTreeNodes(left: FileTreeNode, right: FileTreeNode): number {
  if (left.isDirectory !== right.isDirectory) return left.isDirectory ? -1 : 1;
  return left.name.localeCompare(right.name, undefined, { numeric: true, sensitivity: 'base' });
}

export function filterFileTreeNodes(
  nodes: readonly FileTreeNode[],
  query: string
): FileTreeNode[] {
  const normalized = query.trim().toLowerCase();
  if (!normalized) return [...nodes];
  const matches = nodes.filter((node) => node.name.toLowerCase().includes(normalized));
  return nodes.filter(
    (node) =>
      matches.some((match) => match.path === node.path) ||
      (node.isDirectory && matches.some((match) => match.path.startsWith(`${node.path}/`))) ||
      matches.some((match) => match.isDirectory && node.path.startsWith(`${match.path}/`))
  );
}

export function visibleFileTreeNodes<T extends FileTreeNode>(
  nodes: readonly T[],
  expanded: ReadonlySet<string>,
  compare: (left: T, right: T) => number = compareFileTreeNodes
): T[] {
  const byParent = new Map<string, T[]>();
  const roots: T[] = [];
  for (const node of nodes) {
    if (node.depth === 0) {
      roots.push(node);
      continue;
    }
    const siblings = byParent.get(node.parentPath);
    if (siblings) siblings.push(node);
    else byParent.set(node.parentPath, [node]);
  }

  const visible: T[] = [];
  function emit(list: T[]): void {
    for (const node of [...list].sort(compare)) {
      visible.push(node);
      if (!node.isDirectory || !expanded.has(node.path)) continue;
      const children = byParent.get(node.path);
      if (children) emit(children);
    }
  }
  emit(roots);
  return visible;
}

export function allExplorerDirectoryPaths(nodes: readonly FileTreeNode[]): Set<string> {
  return new Set(nodes.filter((node) => node.isDirectory).map((node) => node.path));
}

export function toggleExplorerDirectory(
  expanded: ReadonlySet<string>,
  node: FileTreeNode
): Set<string> {
  const next = new Set(expanded);
  if (!node.isDirectory) return next;
  if (next.has(node.path)) next.delete(node.path);
  else next.add(node.path);
  return next;
}

export function windowFileTreeNodes<T extends FileTreeNode>(
  nodes: readonly T[],
  scrollTop: number,
  viewportHeight: number,
  rowHeight: number = FILE_TREE_ROW_HEIGHT,
  overscanRows: number = FILE_TREE_OVERSCAN_ROWS
): FileTreeWindow<T> {
  if (nodes.length === 0) {
    return {
      nodes: [],
      startIndex: 0,
      endIndex: 0,
      topSpacerHeight: 0,
      bottomSpacerHeight: 0,
      totalHeight: 0
    };
  }

  const safeRowHeight = Math.max(1, rowHeight);
  const safeViewport = viewportHeight > 0 ? viewportHeight : FILE_TREE_FALLBACK_VIEWPORT_HEIGHT;
  const safeOverscan = Math.max(0, Math.floor(overscanRows));
  const visibleRowCount = Math.max(1, Math.ceil(Math.max(0, safeViewport) / safeRowHeight));
  const maxFirstVisible = Math.max(0, nodes.length - visibleRowCount);
  const firstVisible = Math.min(
    maxFirstVisible,
    Math.max(0, Math.floor(Math.max(0, scrollTop) / safeRowHeight))
  );
  const startIndex = Math.max(0, firstVisible - safeOverscan);
  const endIndex = Math.min(nodes.length, firstVisible + visibleRowCount + safeOverscan);

  return {
    nodes: nodes.slice(startIndex, endIndex),
    startIndex,
    endIndex,
    topSpacerHeight: startIndex * safeRowHeight,
    bottomSpacerHeight: Math.max(0, (nodes.length - endIndex) * safeRowHeight),
    totalHeight: nodes.length * safeRowHeight
  };
}

export function scrollTopForExplorerReveal(
  rowIndex: number,
  currentScrollTop: number,
  viewportHeight: number,
  rowHeight: number = FILE_TREE_ROW_HEIGHT
): number {
  if (rowIndex < 0) return currentScrollTop;
  const safeRowHeight = Math.max(1, rowHeight);
  const safeViewport = Math.max(
    safeRowHeight,
    viewportHeight > 0 ? viewportHeight : FILE_TREE_FALLBACK_VIEWPORT_HEIGHT
  );
  const safeScrollTop = Math.max(0, currentScrollTop);
  const rowTop = rowIndex * safeRowHeight;
  const rowBottom = rowTop + safeRowHeight;
  const viewportBottom = safeScrollTop + safeViewport;
  if (rowTop < safeScrollTop) return rowTop;
  if (rowBottom > viewportBottom) return rowBottom - safeViewport;
  return safeScrollTop;
}

/**
 * The file File History shows for the selected path. Returns `null` when nothing
 * is selected, the path is outside `root`, or it is a loaded directory.
 */
export function fileHistoryTarget(
  root: string,
  selectedPath: string | null,
  nodes: readonly FileTreeNode[]
): { path: string; name: string; relativePath: string } | null {
  const normRoot = root.replace(/\/+$/, '');
  if (!normRoot || !selectedPath?.startsWith(`${normRoot}/`)) return null;
  if (nodes.some((node) => node.path === selectedPath && node.isDirectory)) return null;
  const relativePath = selectedPath.slice(normRoot.length + 1);
  return {
    path: selectedPath,
    name: relativePath.slice(relativePath.lastIndexOf('/') + 1),
    relativePath
  };
}

export function explorerFolderLabel(root: string | null): string {
  if (!root) return '';
  const segments = root.split('/').filter(Boolean);
  return segments[segments.length - 1] ?? root;
}

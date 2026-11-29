/**
 * Checkout-contained file mutation operations for `FilesPanel` via `.NET` `files/action`.
 * Bumps `workbenchSignalsStore` on success so the file tree and source control refresh immediately.
 */

import type { FileOwnershipDto } from '@/shared/api';
import { workbenchSignalsStore, type WorkbenchTarget } from '@/shared/routing';
import { executeExplorerFileAction } from '../api/fileExplorerSocket';
import { joinRelativePath, parentRelativePath } from './fileExplorerMenu';
import { refreshExplorerChangedPath } from './fileExplorerService';
import { explorerFullPath } from './fileExplorerStore.svelte';
import type { FilesClipboardEntry, FilesTreeItem } from '../ui/FilesPanelTree.svelte';

export type PendingFileEntry = {
  kind: 'rename' | 'new-file' | 'new-folder';
  path: string;
  relativePath: string;
};

export async function commitExplorerEntry(args: {
  target: WorkbenchTarget;
  projectRoot: string;
  entry: PendingFileEntry;
  name: string;
  ownership: FileOwnershipDto | null;
  signal: AbortSignal;
  onRenamed: (oldPath: string) => void;
}): Promise<void> {
  const { target, projectRoot, entry, name, ownership, signal, onRenamed } = args;
  const destRel =
    entry.kind === 'rename'
      ? joinRelativePath(parentRelativePath(entry.relativePath), name)
      : joinRelativePath(entry.relativePath, name);
  if (entry.kind === 'rename' && destRel === entry.relativePath) return;

  await executeExplorerFileAction({
    target,
    kind:
      entry.kind === 'rename'
        ? 'rename'
        : entry.kind === 'new-folder'
          ? 'createFolder'
          : 'createFile',
    path: entry.kind === 'rename' ? entry.relativePath : destRel,
    destination: entry.kind === 'rename' ? destRel : undefined,
    expectedOwner: ownership,
    signal
  });
  if (signal.aborted) return;
  if (entry.kind === 'rename') onRenamed(entry.path);
  refreshExplorerChangedPath(explorerFullPath(projectRoot, destRel));
  workbenchSignalsStore.bumpFileTree();
  workbenchSignalsStore.bumpGitWorkingCopy();
}

export async function pasteExplorerClipboard(args: {
  target: WorkbenchTarget;
  projectRoot: string;
  destinationDir: FilesTreeItem;
  clipboard: FilesClipboardEntry;
  ownership: FileOwnershipDto | null;
  signal: AbortSignal;
  onMoved: (oldPath: string) => void;
}): Promise<void> {
  const { target, projectRoot, destinationDir, clipboard, ownership, signal, onMoved } = args;
  const destRel = joinRelativePath(destinationDir.relativePath, clipboard.name);
  await executeExplorerFileAction({
    target,
    kind: clipboard.operation === 'cut' ? 'move' : 'copy',
    path: clipboard.relativePath,
    destination: destRel,
    expectedOwner: ownership,
    signal
  });
  if (signal.aborted) return;
  if (clipboard.operation === 'cut') onMoved(clipboard.path);
  refreshExplorerChangedPath(explorerFullPath(projectRoot, destRel));
  workbenchSignalsStore.bumpFileTree();
  workbenchSignalsStore.bumpGitWorkingCopy();
}

export async function trashExplorerItem(args: {
  target: WorkbenchTarget;
  node: FilesTreeItem;
  ownership: FileOwnershipDto | null;
  signal: AbortSignal;
  onDeleted: (path: string) => void;
}): Promise<void> {
  const { target, node, ownership, signal, onDeleted } = args;
  await executeExplorerFileAction({
    target,
    kind: 'trash',
    path: node.relativePath,
    expectedOwner: ownership,
    signal
  });
  if (signal.aborted) return;
  onDeleted(node.path);
  refreshExplorerChangedPath(node.path);
  workbenchSignalsStore.bumpFileTree();
  workbenchSignalsStore.bumpGitWorkingCopy();
}

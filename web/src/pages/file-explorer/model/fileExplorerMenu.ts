/**
 * Pure context-menu item builder, scope-option builder, and path helpers for `FilesPanel`.
 */

import type { WorkbenchTarget } from '@/shared/routing';
import type {
  ExplorerCheckoutOption,
  ExplorerSearchNameMatch
} from '../api/fileExplorerSocket';
import {
  canonicalExplorerPath,
  explorerFullPath
} from './fileExplorerStore.svelte';
import { explorerFolderLabel } from './fileExplorerTreeModel';
import type { ScopeOption } from '../ui/FilesPanelHeader.svelte';
import type {
  FilesClipboardEntry,
  FilesContextMenuItem,
  FilesTreeItem
} from '../ui/FilesPanelTree.svelte';

export function parentRelativePath(rel: string): string {
  const cut = rel.lastIndexOf('/');
  return cut < 0 ? '' : rel.slice(0, cut);
}

export function joinRelativePath(parent: string, name: string): string {
  return parent ? `${parent}/${name}` : name;
}

export function buildFilesScopeOptions(
  baseRoot: string,
  checkouts: readonly ExplorerCheckoutOption[],
  viewing: boolean
): ScopeOption[] {
  if (!baseRoot) return [];
  const normBase = canonicalExplorerPath(baseRoot);
  return [
    {
      path: normBase,
      label: viewing ? explorerFolderLabel(baseRoot) : `${explorerFolderLabel(baseRoot)} (session)`
    },
    ...checkouts
      .filter((checkout) => canonicalExplorerPath(checkout.path) !== normBase)
      .map((checkout) => ({
        path: canonicalExplorerPath(checkout.path),
        label: checkout.branch.trim()
          ? `${explorerFolderLabel(checkout.path)} — ${checkout.branch.trim()}`
          : explorerFolderLabel(checkout.path)
      }))
  ];
}

export function mapSearchMatchesToTreeItems(
  matches: readonly ExplorerSearchNameMatch[],
  projectRoot: string,
  selectedPath: string | null
): FilesTreeItem[] {
  return matches.map<FilesTreeItem>((match) => {
    const rel = (match.relativePath || match.path).replace(/^\/+/, '');
    const fullPath = explorerFullPath(projectRoot, rel);
    return {
      path: fullPath,
      relativePath: rel,
      name: match.name,
      isDirectory: match.isDirectory,
      excluded: false,
      parentPath: projectRoot,
      depth: 0,
      childCount: 0,
      ignored: false,
      treePath: rel,
      treeParentPath: '',
      hasChildren: false,
      expanded: false,
      selected: fullPath === selectedPath,
      searchResult: true
    };
  });
}

export function buildFilesContextMenuItems(args: {
  node: FilesTreeItem;
  canMutate: boolean;
  mutationReason: string;
  fileClipboard: FilesClipboardEntry | null;
  includeExcluded: boolean;
  target: WorkbenchTarget | null;
  onAction: (node: FilesTreeItem, id: string) => void;
}): FilesContextMenuItem[] {
  const { node, canMutate, mutationReason, fileClipboard, includeExcluded, target, onAction } = args;
  const mutationDisabled = !canMutate;
  const reason = mutationDisabled ? mutationReason : undefined;
  const isRemote = Boolean(target && target.machine !== 'local');

  return [
    ...(node.isDirectory
      ? [
          {
            id: 'new-file',
            label: 'New File',
            disabled: mutationDisabled,
            title: reason,
            onselect: () => onAction(node, 'new-file')
          },
          {
            id: 'new-folder',
            label: 'New Folder',
            disabled: mutationDisabled,
            title: reason,
            onselect: () => onAction(node, 'new-folder')
          },
          {
            id: 'paste',
            label: 'Paste',
            disabled: mutationDisabled || !fileClipboard,
            title: reason ?? (fileClipboard ? undefined : 'Copy or cut a file first.'),
            onselect: () => onAction(node, 'paste')
          }
        ]
      : []),
    {
      id: 'open-timeline',
      label: 'Open Timeline',
      separatorBefore: node.isDirectory,
      disabled: node.isDirectory,
      onselect: () => onAction(node, 'open-timeline')
    },
    {
      id: 'git-file-history',
      label: 'Git: View File History',
      disabled: node.isDirectory,
      onselect: () => onAction(node, 'git-file-history')
    },
    {
      id: 'cut',
      label: 'Cut',
      separatorBefore: true,
      disabled: mutationDisabled,
      title: reason,
      onselect: () => onAction(node, 'cut')
    },
    {
      id: 'copy',
      label: 'Copy',
      onselect: () => onAction(node, 'copy')
    },
    {
      id: 'copy-path',
      label: 'Copy Path',
      onselect: () => onAction(node, 'copy-path')
    },
    {
      id: 'rename',
      label: 'Rename',
      separatorBefore: true,
      disabled: mutationDisabled,
      title: reason,
      onselect: () => onAction(node, 'rename')
    },
    {
      id: 'delete',
      label: 'Delete',
      danger: true,
      disabled: mutationDisabled,
      title: reason,
      onselect: () => onAction(node, 'delete')
    },
    {
      id: 'reveal-in-finder',
      label: 'Reveal in Finder',
      separatorBefore: true,
      disabled: isRemote,
      title: isRemote ? 'Reveal in Finder is only available for local files.' : undefined,
      onselect: () => onAction(node, 'reveal-in-finder')
    },
    {
      id: 'toggle-excluded',
      label: includeExcluded ? 'Hide Excluded Files' : 'Show Excluded Files',
      onselect: () => onAction(node, 'toggle-excluded')
    }
  ];
}

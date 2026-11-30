/**
 * Row actions offered by the File Explorer context menu.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/filesPanelActions.ts`.
 */

import type { FileTreeNode } from './fileExplorerTreeModel';

export type FilesPanelActionId =
  | 'new-file'
  | 'new-folder'
  | 'rename'
  | 'delete'
  | 'reveal-in-finder'
  | 'copy-path';

export interface FilesPanelAction {
  id: FilesPanelActionId;
  label: string;
  destructive: boolean;
}

const ROW_ACTIONS: readonly FilesPanelAction[] = [
  { id: 'rename', label: 'Rename', destructive: false },
  { id: 'delete', label: 'Delete', destructive: true },
  { id: 'reveal-in-finder', label: 'Reveal in Finder', destructive: false },
  { id: 'copy-path', label: 'Copy path', destructive: false }
];

const FOLDER_ACTIONS: readonly FilesPanelAction[] = [
  { id: 'new-file', label: 'New file', destructive: false },
  { id: 'new-folder', label: 'New folder', destructive: false }
];

/** Every action for one row, in the order the menu draws them. */
export function filesPanelActions(node: FileTreeNode): FilesPanelAction[] {
  return node.isDirectory ? [...FOLDER_ACTIONS, ...ROW_ACTIONS] : [...ROW_ACTIONS];
}

export { default as FileExplorerPage } from './ui/FileExplorerPage.svelte';
export { default as FilesPanel } from './ui/FilesPanel.svelte';
export { default as FileTreeRow } from './ui/FileTreeRow.svelte';
export { default as FileHistoryPane } from './ui/FileHistoryPane.svelte';
export {
  fileExplorerState,
  requestFileExplorerFilterFocus,
  type ExplorerTreeNode
} from './model/fileExplorerStore.svelte';
export {
  FILE_TREE_ROW_HEIGHT,
  compareFileTreeNodes,
  fileHistoryTarget,
  filterFileTreeNodes,
  visibleFileTreeNodes,
  windowFileTreeNodes,
  type FileTreeNode,
  type FileTreeWindow
} from './model/fileExplorerTreeModel';
export {
  filesPanelActions,
  type FilesPanelAction,
  type FilesPanelActionId
} from './model/fileExplorerActions';

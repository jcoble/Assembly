export {
  combineStagedAndUnstagedDiff,
  isDiffMode,
  mapGitBranchListDto,
  mapGitChangedFileDto,
  mapGitCommitDto,
  mapGitCommitFileDto,
  mapGitFileDiffDto,
  mapGitStashDto,
  mapGitStatusDto,
  type DiffMode,
  type GitBranchCatalog,
  type GitBranchItem,
  type GitCommitEntry,
  type GitCommitFileEntry,
  type GitDiffRecord,
  type GitRepositorySummaryRecord,
  type GitStashItem,
  type GitStatusEntry,
  type GitWorkingCopyStatus,
  type GitWorkingFile,
  type GitWorkingStatus
} from './model/gitStatusEntry';
export { gitWorkingCopyStore } from './model/gitWorkingCopyStore.svelte';
export {
  buildGitStatusFileGroups,
  canLoadMoreGitHistory,
  clearSelectedGitFile,
  createGitPanelState,
  describeGitBranch,
  describeGitBranchTitle,
  describeGitError,
  describeGitFileChange,
  describeGitHistoryCount,
  describeGitHistoryFooter,
  describeGitStatusGroups,
  gitFileTitle,
  gitPanel,
  gitStatusGroupActionLabel,
  hasGitFileUnstagedChanges,
  hasStagedChanges,
  isGitFileDeleted,
  isGitFileStaged,
  isGitFileUntracked,
  isNotARepositoryError,
  isPlainFolderError,
  repositoryLabel,
  resetGitPanelState,
  type GitActionKind,
  type GitPanelState,
  type GitStatusFileGroup,
  type GitStatusGroupId,
  type GitSurfaceOwner
} from './model/gitPanelStore.svelte';
export {
  COMMIT_HISTORY_LIMIT,
  absolutePathWithin,
  createGitRepositoryService,
  gitRepositoryService,
  type GitRepositoryService
} from './model/gitRepositoryService';
export {
  COMMIT_FILES_DESKTOP_ONLY_MESSAGE,
  MERGE_HAS_NO_CHANGES_MESSAGE,
  UNREADABLE_PATH_MESSAGE,
  commitFilesEntry,
  createGitCommitFilesEntry,
  createGitCommitFilesState,
  describeCommitFiles,
  gitCommitFiles,
  gitCommitFilesView,
  isCommitExpanded,
  isUnreadableGitPath,
  resetGitCommitFilesState,
  resetGitCommitFilesView,
  splitRepositoryPath,
  summarizeCommitFiles,
  type GitCommitFilesEntry,
  type GitCommitFilesState,
  type GitCommitFilesViewState
} from './model/gitCommitFilesStore.svelte';
export {
  createGitCommitFilesService,
  gitCommitFilesService,
  type CommitDiffTarget,
  type GitCommitFilesService,
  type GitCommitFilesServiceOptions
} from './model/gitCommitFilesService';
export {
  branchLabelFromRef,
  gitCommitGraphKind,
  gitCommitOwnershipBadges,
  gitCommitRefSummary,
  gitCommitTopologyLabel,
  gitRefLabels,
  isRemoteRefLabel,
  type GitCommitGraphKind,
  type GitCommitOwnershipBadge,
  type GitCommitOwnershipBadgeInput,
  type GitCommitOwnershipBadgeTone,
  type GitGraphRefSummary
} from './model/gitCommitMeta';
export {
  buildGitTaskLink,
  buildGitTaskLinksFromText,
  buildGitTaskSearchTarget,
  buildGitTaskSearchTargetsFromText,
  extractGitTaskIDs,
  normalizeGitTaskID,
  type GitTaskID,
  type GitTaskLink,
  type GitTaskLinkOptions,
  type GitTaskSearchTarget
} from './model/gitTaskLinks';
export {
  clearExpectedSourceCache,
  invalidateExpectedSourceIfStale,
  isSourceChangedError,
  resolveExpectedSourceForProject,
  resolveExpectedSourceForTarget
} from './model/gitSourceGuard';
export {
  checkoutRefusalSentence,
  startCheckoutBranchSwitch,
  type BranchSwitchCallbacks,
  type BranchSwitchHandle
} from './model/gitSessionBranchSwitch';
export {
  createEngineCheckoutObserver,
  observeEngineCheckoutRow,
  type EngineCheckoutObserver,
  type EngineCheckoutObserverOptions,
  type EngineCheckoutRowOutcome
} from './model/engineCheckoutObserver';
export {
  placeSourceControlContextMenu,
  snapshotSourceControlCommitFileMenu,
  snapshotSourceControlCommitMenu,
  snapshotSourceControlFileMenu,
  sourceControlCommitContextMenuItems,
  sourceControlCommitFileContextMenuItems,
  sourceControlContextMenuAnchor,
  sourceControlFileContextMenuItems,
  type SourceControlCommitAction,
  type SourceControlCommitFileAction,
  type SourceControlCommitFileMenuSnapshot,
  type SourceControlCommitHandler,
  type SourceControlCommitMenuSnapshot,
  type SourceControlContextMenuAction,
  type SourceControlContextMenuAnchor,
  type SourceControlContextMenuItem,
  type SourceControlContextMenuSnapshot,
  type SourceControlFileAction,
  type SourceControlFileHandler,
  type SourceControlFileMenuOptions,
  type SourceControlFileMenuSnapshot,
  type SourceControlMenuSnapshot
} from './model/gitContextMenu';
export { default as GitContextMenu } from './ui/GitContextMenu.svelte';

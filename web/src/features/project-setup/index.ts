export { default as ProjectSetupDialog } from './ui/ProjectSetupDialog.svelte';
export {
  evaluateParentRepoGuard,
  filterAndSortFolders,
  folderBaseName,
  normalizeFolderListingEntries,
  normalizeFolderPath,
  parentFolderPath,
  sanitizeProjectFolderSlug,
  shortDisplayPath,
  suggestProjectTitleFromPath,
  suggestProjectTitleFromUrl,
  validateProjectFolderName,
  type FilteredFolderEntry,
  type FolderEntry,
  type FolderMatchSpan,
  type ParentRepoGuardState
} from './model/folderFilter';

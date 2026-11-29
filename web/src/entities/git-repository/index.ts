export type { GitStatusEntry, GitWorkingCopyStatus } from './model/gitStatusEntry';
export { gitWorkingCopyStore } from './model/gitWorkingCopyStore.svelte';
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

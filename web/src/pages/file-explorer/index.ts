import { focusNativeFilesFilter } from '@/shared/native-host';

export { default as FileExplorerPage } from './ui/FileExplorerPage.svelte';
export { default as FileHistoryPane } from './ui/FileHistoryPane.svelte';

/** Moves native keyboard focus into the GPUIKit Files filter input. */
export function requestFileExplorerFilterFocus(): void {
  focusNativeFilesFilter();
}

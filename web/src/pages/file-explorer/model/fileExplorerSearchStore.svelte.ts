/**
 * Connection-owned paginated file-name search state for `FilesPanel` via `.NET` `files/search`.
 */

import { isSocketAbort, type FileOwnershipDto } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import type { WorkbenchTarget } from '@/shared/routing';
import {
  cancelExplorerSearch,
  searchExplorerNames,
  type ExplorerSearchNameMatch
} from '../api/fileExplorerSocket';

export function createFileExplorerSearchStore() {
  const scope = createAbortScope();
  let generation = 0;
  let searchId: string | null = null;
  let disposed = false;

  const state = $state<{
    matches: ExplorerSearchNameMatch[];
    more: boolean;
    loading: boolean;
    error: string | null;
  }>({
    matches: [],
    more: false,
    loading: false,
    error: null
  });

  function cancel(): void {
    generation += 1;
    scope.next();
    const id = searchId;
    searchId = null;
    if (id) void cancelExplorerSearch(id);
    state.matches = [];
    state.more = false;
    state.loading = false;
    state.error = null;
  }

  async function runPage(args: {
    target: WorkbenchTarget;
    query: string;
    includeExcluded: boolean;
    ownership: FileOwnershipDto | null;
    replace: boolean;
  }): Promise<void> {
    const trimmed = args.query.trim();
    if (!trimmed || disposed) {
      cancel();
      return;
    }
    if (args.replace) {
      cancel();
    } else if (!state.more || state.loading) {
      return;
    }

    const activeGen = generation;
    const existingId = args.replace ? null : searchId;
    const signal = scope.next();
    state.loading = true;
    state.error = null;

    try {
      const page = await searchExplorerNames({
        target: args.target,
        query: trimmed,
        includeExcluded: args.includeExcluded,
        searchId: existingId,
        pageSize: 50,
        expectedOwner: args.ownership,
        signal
      });
      if (signal.aborted || disposed || activeGen !== generation) return;
      searchId = page.more ? page.searchId : null;
      state.more = page.more;
      state.matches = args.replace ? page.names : [...state.matches, ...page.names];
      if (!page.more && page.searchId) void cancelExplorerSearch(page.searchId);
    } catch (error) {
      if (signal.aborted || disposed || isSocketAbort(error)) return;
      if (activeGen === generation) {
        state.error = error instanceof Error ? error.message : String(error);
      }
    } finally {
      if (!disposed && activeGen === generation) {
        state.loading = false;
      }
    }
  }

  function dispose(): void {
    disposed = true;
    cancel();
    scope.dispose();
  }

  return {
    get state() {
      return state;
    },
    runPage,
    cancel,
    dispose
  };
}

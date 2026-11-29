/**
 * Pure, testable async load coordinator for Session History.
 *
 * Keeps project paging (`projectScope`) and expanded card details (`detailScope`) on independent
 * `AbortScope`s so opening a card never cancels an in-flight project load, while filter/session
 * changes or teardown abort both cleanly and discard late stale responses.
 */

import type { AbortScope } from '@/shared/lib';
import type { SessionHistoryLoadOutcome, RepositoryCheckouts } from './sessionHistoryLoad.ts';
import { sessionHistoryLoadOutcome } from './sessionHistoryLoad.ts';
import type { SessionLibraryRecord } from './sessionLibraryModel.ts';

export type SessionHistoryDetailSlice = Pick<
  SessionLibraryRecord,
  'firstPrompt' | 'latestTurns' | 'messageCount' | 'startComplete'
>;

export interface SessionHistoryLoadControllerDeps {
  createScope: () => AbortScope;
  refreshProject: (keys: ReadonlySet<string>, signal: AbortSignal) => Promise<SessionLibraryRecord[]>;
  fetchProjectCheckouts: (
    projectKey: string,
    machine: string,
    signal: AbortSignal
  ) => Promise<RepositoryCheckouts | null>;
  refreshCardDetail: (
    record: SessionLibraryRecord,
    signal: AbortSignal
  ) => Promise<SessionLibraryRecord | null>;
  releaseKeys: (keys?: ReadonlySet<string>) => void;
}

export type ProjectLoadResult =
  | { status: 'aborted' }
  | { status: 'done'; outcome: SessionHistoryLoadOutcome };

export type CardDetailLoadResult =
  | { status: 'aborted' }
  | { status: 'failed'; error: unknown }
  | { status: 'done'; detail: SessionHistoryDetailSlice | null };

export interface SessionHistoryLoadController {
  loadProject(args: {
    projectKey: string;
    machine: string;
    keys: ReadonlySet<string>;
  }): Promise<ProjectLoadResult>;
  loadOlder(keys: ReadonlySet<string>): Promise<
    { status: 'aborted' } | { status: 'failed'; error: unknown } | { status: 'done'; records: SessionLibraryRecord[] }
  >;
  loadCardDetail(record: SessionLibraryRecord): Promise<CardDetailLoadResult>;
  cancelProjectLoads(): void;
  cancelCardDetails(keys?: ReadonlySet<string>): void;
  cancelAll(): void;
  dispose(): void;
}

export function createSessionHistoryLoadController(
  deps: SessionHistoryLoadControllerDeps
): SessionHistoryLoadController {
  const projectScope = deps.createScope();
  const detailScope = deps.createScope();
  let projectVersion = 0;
  let detailVersion = 0;
  let disposed = false;

  function cancelProjectLoads(): void {
    projectVersion += 1;
    projectScope.next();
  }

  function cancelCardDetails(keys?: ReadonlySet<string>): void {
    detailVersion += 1;
    detailScope.next();
    deps.releaseKeys(keys);
  }

  function cancelAll(): void {
    cancelProjectLoads();
    cancelCardDetails();
  }

  async function loadProject(args: {
    projectKey: string;
    machine: string;
    keys: ReadonlySet<string>;
  }): Promise<ProjectLoadResult> {
    if (disposed) return { status: 'aborted' };
    const version = ++projectVersion;
    const signal = projectScope.next();
    const [refreshed, checkouts] = await Promise.allSettled([
      deps.refreshProject(args.keys, signal),
      deps.fetchProjectCheckouts(args.projectKey, args.machine, signal)
    ]);
    if (disposed || signal.aborted || version !== projectVersion) {
      deps.releaseKeys(args.keys);
      return { status: 'aborted' };
    }
    const outcome = sessionHistoryLoadOutcome({
      requestedKeys: args.keys,
      refreshed,
      checkouts
    });
    deps.releaseKeys(args.keys);
    return { status: 'done', outcome };
  }

  async function loadOlder(keys: ReadonlySet<string>): Promise<
    { status: 'aborted' } | { status: 'failed'; error: unknown } | { status: 'done'; records: SessionLibraryRecord[] }
  > {
    if (disposed || keys.size === 0) return { status: 'aborted' };
    const version = ++projectVersion;
    const signal = projectScope.signal;
    if (signal.aborted) return { status: 'aborted' };
    try {
      const records = await deps.refreshProject(keys, signal);
      if (disposed || signal.aborted || version !== projectVersion) {
        return { status: 'aborted' };
      }
      return { status: 'done', records };
    } catch (error) {
      if (disposed || signal.aborted || version !== projectVersion) {
        return { status: 'aborted' };
      }
      return { status: 'failed', error };
    } finally {
      deps.releaseKeys(keys);
    }
  }

  async function loadCardDetail(record: SessionLibraryRecord): Promise<CardDetailLoadResult> {
    if (disposed) return { status: 'aborted' };
    const version = ++detailVersion;
    const signal = detailScope.next();
    const keySet = new Set([record.key]);
    try {
      const loaded = await deps.refreshCardDetail(record, signal);
      if (disposed || signal.aborted || version !== detailVersion) {
        deps.releaseKeys(keySet);
        return { status: 'aborted' };
      }
      deps.releaseKeys(keySet);
      return {
        status: 'done',
        detail: loaded
          ? {
              firstPrompt: loaded.firstPrompt,
              latestTurns: loaded.latestTurns,
              messageCount: loaded.messageCount,
              startComplete: loaded.startComplete
            }
          : null
      };
    } catch (error) {
      deps.releaseKeys(keySet);
      if (disposed || signal.aborted || version !== detailVersion) {
        return { status: 'aborted' };
      }
      return { status: 'failed', error };
    }
  }

  function dispose(): void {
    disposed = true;
    projectVersion += 1;
    detailVersion += 1;
    projectScope.dispose();
    detailScope.dispose();
    deps.releaseKeys();
  }

  return {
    loadProject,
    loadOlder,
    loadCardDetail,
    cancelProjectLoads,
    cancelCardDetails,
    cancelAll,
    dispose
  };
}

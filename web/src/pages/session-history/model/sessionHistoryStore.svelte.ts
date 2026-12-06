/**
 * Reactive rune store owning the Session History panel's `.NET` host, independent
 * project/card abort scopes, collapse/window paging, and session actions.
 */

import { machineDirectoryStore } from '@/entities/machine';
import { projectDirectoryStore } from '@/entities/project';
import { isSocketAbort, socketConnectionStore } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
import {
  deleteSessionHistoryRecord,
  fetchSessionHistoryCheckouts,
  importProviderConversation,
  openPathInHost,
  revealPathInHost,
  subscribeSessionHistoryRail
} from '../api/sessionHistorySocket';
import {
  sessionHistoryActions,
  sessionHistoryIdentity,
  sessionResumeCommand,
  sessionTranscriptImport,
  type SessionHistoryActionId
} from './sessionHistoryActions';
import { createDotnetSessionHistoryHost } from './sessionHistoryHost';
import type { RepositoryCheckouts, SessionHistoryLoadOutcome } from './sessionHistoryLoad';
import {
  createSessionHistoryLoadController,
  type SessionHistoryDetailSlice
} from './sessionHistoryLoadController';
import {
  buildSessionHistoryViewModel,
  createSessionHistoryCollapseState,
  createSessionHistoryWindowState,
  extendSessionHistoryWindow,
  isSessionHistoryGroupOpen,
  resetSessionHistoryWindowOnFilterChange,
  toggleSessionHistoryGroup,
  type SessionHistoryProjectGroup,
  type SessionHistoryRow,
  type SessionHistoryViewModel
} from './sessionHistoryViewModel';
import type {
  HistoryOwnedSession,
  HistoryProviderSession,
  SessionHistoryScope,
  SessionLibraryRecord
} from './sessionLibraryModel';
import {
  resetSessionLibraryState,
  sessionLibraryState,
  setSessionLibraryQuery
} from './sessionLibraryStore.svelte';

export const SESSION_HISTORY_SCOPE_OPTIONS: readonly {
  value: SessionHistoryScope;
  label: string;
}[] = [
  { value: 'workspace', label: 'Workspace' },
  { value: 'project', label: 'Project' },
  { value: 'all', label: 'All' }
];

export class SessionHistoryPanelStore {
  ownedSessions = $state<HistoryOwnedSession[]>([]);
  availableSessions = $state<HistoryProviderSession[]>([]);
  scanning = $state(false);
  actionNotice = $state<string | null>(null);
  expandedKey = $state<string | null>(null);
  collapseState = $state(createSessionHistoryCollapseState());
  windowState = $state(createSessionHistoryWindowState());
  pendingDelete = $state<SessionLibraryRecord | null>(null);
  loadedRecords = $state<SessionLibraryRecord[]>([]);
  loadOutcome = $state<SessionHistoryLoadOutcome | null>(null);
  loadingProjectKey = $state<string | null>(null);
  loadingOlder = $state(false);
  checkouts = $state<RepositoryCheckouts>({});
  detailsByKey = $state<Record<string, SessionHistoryDetailSlice>>({});
  detailLoadingKey = $state<string | null>(null);

  #disposed = false;
  #visible = false;
  #target: WorkbenchTarget | null = null;
  #rescanScope = createAbortScope();
  #unsubs: Array<() => void> = [];
  readonly #host;
  readonly #controller;

  constructor() {
    resetSessionLibraryState();
    this.#host = createDotnetSessionHistoryHost({
      getProjects: () => projectDirectoryStore.list,
      onOwnedUpdated: (sessions) => {
        if (!this.#disposed) this.ownedSessions = sessions;
      },
      onAvailableUpdated: (sessions) => {
        if (!this.#disposed) this.availableSessions = sessions;
      },
      onScanningChanged: (active) => {
        if (!this.#disposed) this.scanning = active;
      },
      onOpenOwned: async (record) => {
        if (!record.ownedId) return;
        workbenchNavigationStore.jumpToSession({
          id: record.ownedId,
          machine: record.machine === 'local' ? null : record.machine,
          title: record.title
        });
      },
      onDeleteOwned: async (record) => {
        if (!record.ownedId) return;
        await deleteSessionHistoryRecord(record.ownedId);
      }
    });

    this.#controller = createSessionHistoryLoadController({
      createScope: createAbortScope,
      refreshProject: async (keys, signal) =>
        await this.#host.service.refresh(keys, undefined, { signal }),
      fetchProjectCheckouts: async (projectKey, machine, signal) =>
        await this.#groupCheckouts(projectKey, machine, signal),
      refreshCardDetail: async (record, signal) => {
        const refreshed = await this.#host.service.refresh(
          new Set([record.key]),
          record.canonicalCwd.trim() ? { projectPath: record.canonicalCwd.trim() } : undefined,
          { includeDetails: true, signal }
        );
        return refreshed.find((candidate) => candidate.key === record.key) ?? null;
      },
      releaseKeys: (keys) => this.#host.service.release(keys)
    });
  }

  syncContext(visible: boolean, target: WorkbenchTarget | null): void {
    this.#visible = visible;
    this.#target = target;
  }

  mount(): () => void {
    const unsubRail = subscribeSessionHistoryRail((event) => {
      if (!this.#disposed && this.#visible && (event.type === 'change' || event.type === 'state')) {
        void this.triggerRescan();
      }
    });
    const unsubReconnect = socketConnectionStore.onReconnected(() => {
      if (!this.#disposed && this.#visible) void this.triggerRescan();
    });
    this.#unsubs = [unsubRail, unsubReconnect];
    return () => this.dispose();
  }

  machineLabelFor(machine: string): string {
    if (!machine || machine === 'local') return 'This machine';
    return machineDirectoryStore.getByName(machine)?.name ?? machine;
  }

  #describeError(error: unknown): string {
    if (error instanceof Error) return error.message;
    return String(error);
  }

  async #groupCheckouts(
    projectKey: string,
    machine: string,
    signal: AbortSignal
  ): Promise<RepositoryCheckouts | null> {
    if (machine !== 'local') return null;
    const match = this.ownedSessions.find(
      (session) => session.machine === 'local' && session.projectGroupKey === projectKey
    );
    if (!match) return null;
    try {
      const worktrees = await fetchSessionHistoryCheckouts(match.ownedId, {
        signal,
        key: `sessionHistory:checkouts:${projectKey}`
      });
      return { [projectKey]: worktrees };
    } catch {
      return null;
    }
  }

  resetGroupState(): void {
    this.#controller.cancelAll();
    this.loadedRecords = [];
    this.loadOutcome = null;
    this.checkouts = {};
    this.collapseState = createSessionHistoryCollapseState();
    this.loadingProjectKey = null;
    this.loadingOlder = false;
    this.expandedKey = null;
    this.detailsByKey = {};
    this.detailLoadingKey = null;
  }

  search(value: string): void {
    setSessionLibraryQuery(value);
    this.windowState = resetSessionHistoryWindowOnFilterChange(this.windowState, { query: value });
    this.resetGroupState();
  }

  setScope(value: string): void {
    if (!SESSION_HISTORY_SCOPE_OPTIONS.some((option) => option.value === value)) return;
    sessionLibraryState.scope = value as SessionHistoryScope;
    this.windowState = createSessionHistoryWindowState({
      query: sessionLibraryState.query,
      provider: sessionLibraryState.provider
    });
  }

  async triggerRescan(): Promise<void> {
    const signal = this.#rescanScope.next();
    try {
      await this.#host.rescan(signal);
    } catch (error) {
      if (!signal.aborted && !this.#disposed && !isSocketAbort(error)) {
        this.actionNotice = this.#describeError(error);
      }
    }
  }

  async toggleProject(project: SessionHistoryProjectGroup, reload = false): Promise<void> {
    const closing =
      !reload && isSessionHistoryGroupOpen(this.collapseState, 'project', project.key);
    this.resetGroupState();
    if (closing) return;

    const keys = new Set(
      project.worktrees.flatMap((worktree) => worktree.rows.map((row) => row.record.key))
    );
    this.collapseState = toggleSessionHistoryGroup(this.collapseState, 'project', project.key);
    this.loadingProjectKey = project.key;

    const result = await this.#controller.loadProject({
      projectKey: project.key,
      machine: project.machine,
      keys
    });
    if (this.#disposed || !this.#visible || result.status === 'aborted') return;
    this.loadingProjectKey = null;
    this.loadOutcome = result.outcome;
    this.loadedRecords = [...result.outcome.records];
    this.checkouts = result.outcome.checkouts;
  }

  toggleWorktree(key: string): void {
    this.#controller.cancelCardDetails();
    this.expandedKey = null;
    this.detailsByKey = {};
    this.detailLoadingKey = null;
    this.collapseState = toggleSessionHistoryGroup(this.collapseState, 'worktree', key);
  }

  async loadOlderVisibleSessions(
    summaryRecords: readonly SessionLibraryRecord[],
    summaryViewModel: SessionHistoryViewModel,
    loadedProjects: ReadonlyMap<string, SessionHistoryProjectGroup>
  ): Promise<void> {
    if (this.loadingOlder || !this.#visible) return;
    const project = summaryViewModel.projects.find((candidate) =>
      isSessionHistoryGroupOpen(this.collapseState, 'project', candidate.key)
    );
    const loadedProject = project ? loadedProjects.get(project.key) : null;
    if (!loadedProject) return;
    const pending = loadedProject.worktrees.filter(
      (worktree) =>
        worktree.olderCount > 0 &&
        (loadedProject.singleCheckout ||
          isSessionHistoryGroupOpen(this.collapseState, 'worktree', worktree.key))
    );
    if (pending.length === 0) return;

    this.loadingOlder = true;
    try {
      for (const worktree of pending) {
        const loadedKeys = new Set(this.loadedRecords.map((record) => record.key));
        const nextWindowState = extendSessionHistoryWindow(this.windowState, worktree.key);
        this.windowState = nextWindowState;
        const nextProject = buildSessionHistoryViewModel(summaryRecords, {
          query: sessionLibraryState.query,
          windowState: nextWindowState
        }).projects.find((candidate) => candidate.key === project?.key);
        const nextWorktree = nextProject?.worktrees.find(
          (candidate) => candidate.key === worktree.key
        );
        const keys = new Set(
          (nextWorktree?.rows ?? [])
            .filter((row) => !loadedKeys.has(row.record.key))
            .map((row) => row.record.key)
        );
        if (keys.size === 0) continue;
        const result = await this.#controller.loadOlder(keys);
        if (result.status === 'aborted' || this.#disposed) return;
        if (result.status === 'done') {
          this.loadedRecords = [
            ...new Map(
              [...this.loadedRecords, ...result.records].map((record) => [record.key, record])
            ).values()
          ];
        }
      }
    } finally {
      if (!this.#disposed) this.loadingOlder = false;
    }
  }

  async copyText(value: string | null): Promise<void> {
    if (!value || typeof navigator === 'undefined' || !navigator.clipboard?.writeText) return;
    await navigator.clipboard.writeText(value);
  }

  async runAction(record: SessionLibraryRecord, id: SessionHistoryActionId): Promise<void> {
    this.actionNotice = null;
    const allowed = sessionHistoryActions(record, this.scanning, false).find(
      (action) => action.id === id
    );
    if (!allowed?.enabled) return;

    try {
      switch (id) {
        case 'resume-assembly': {
          if (record.ownedId) {
            await this.#host.service.open(record);
            return;
          }
          const req = sessionTranscriptImport(record);
          if (req) {
            const imported = await importProviderConversation(req);
            if (!this.#disposed && imported?.sessionId) {
              const targetMachine =
                imported.machine && imported.machine !== 'local'
                  ? imported.machine
                  : record.machine === 'local'
                    ? null
                    : record.machine;
              workbenchNavigationStore.jumpToSession({
                id: imported.sessionId,
                machine: targetMachine,
                title: imported.title ?? record.title
              });
              void this.triggerRescan();
            }
          }
          return;
        }
        case 'view-log':
          if (record.logPath) {
            workbenchNavigationStore.openFile({ target: this.#target, path: record.logPath });
          }
          return;
        case 'open-log':
          if (record.logPath) {
            await openPathInHost(record.logPath, {
              machine: record.machine === 'local' ? null : record.machine
            });
          }
          return;
        case 'reveal-log':
          if (record.logPath) {
            await revealPathInHost(record.logPath, {
              machine: record.machine === 'local' ? null : record.machine
            });
          }
          return;
        case 'open-working-directory':
          await openPathInHost(record.canonicalCwd, {
            machine: record.machine === 'local' ? null : record.machine
          });
          return;
        case 'copy-resume-command':
          await this.copyText(sessionResumeCommand(record));
          return;
        case 'copy-session-id':
          await this.copyText(sessionHistoryIdentity(record));
          return;
        case 'copy-log-path':
          await this.copyText(record.logPath);
          return;
        case 'delete':
          this.pendingDelete = record;
          return;
      }
    } catch (error) {
      if (!this.#disposed) this.actionNotice = this.#describeError(error);
    }
  }

  async confirmDelete(): Promise<void> {
    const record = this.pendingDelete;
    this.pendingDelete = null;
    if (!record) return;
    try {
      await this.#host.service.delete(record);
      if (!this.#disposed) void this.triggerRescan();
    } catch (error) {
      if (!this.#disposed) this.actionNotice = this.#describeError(error);
    }
  }

  async toggleCard(row: SessionHistoryRow): Promise<void> {
    const key = row.record.key;
    if (this.expandedKey === key) {
      this.#controller.cancelCardDetails(new Set([key]));
      const next = { ...this.detailsByKey };
      delete next[key];
      this.detailsByKey = next;
      this.detailLoadingKey = null;
      this.expandedKey = null;
      return;
    }
    this.#controller.cancelCardDetails();
    this.expandedKey = key;
    this.detailLoadingKey = key;
    const result = await this.#controller.loadCardDetail(row.record);
    if (this.#disposed || result.status === 'aborted' || this.expandedKey !== key) return;
    this.detailLoadingKey = null;
    if (result.status === 'done' && result.detail) {
      this.detailsByKey = { ...this.detailsByKey, [key]: result.detail };
    }
  }

  dispose(): void {
    this.#disposed = true;
    for (const unsub of this.#unsubs) unsub();
    this.#unsubs = [];
    this.#rescanScope.dispose();
    this.#controller.dispose();
    this.#host.release();
  }
}

/**
 * Svelte 5 runes store for Project Actions (the Run tab of the right panel).
 *
 * Persists definitions and run records through `.NET` `preferences` (`preferencesStore`),
 * spawns and stops real owner-less local command terminals via `/socket/terminal`,
 * and surfaces typed `BackendGapError` calmly for listening-port discovery (`processes/listRuntimeContexts`)
 * and standalone rail run-sessions (`sessions/createRunSession`).
 */

import { BackendGapError, isSocketAbort } from '@/shared/api';
import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
import { createAbortScope } from '@/shared/lib';
import { workbenchNavigationStore } from '@/shared/routing';
import {
  createRunSession,
  fetchListeningProcesses,
  killListeningProcess,
  listProjectActionTerminals,
  startProjectActionTerminal,
  stopProjectActionTerminal,
  type ProjectScanTarget
} from '../api/projectActionsSocket';
import {
  STORAGE_WRITE_FAILED_MESSAGE,
  buildProjectActionFromDraft,
  buildProjectActionRows,
  describeProjectActionProblem,
  folderName,
  mintProjectActionId,
  parseProjectActionDefinitions,
  parseProjectActionRuns,
  toPersistedDefinitions,
  toPersistedRuns,
  type ProjectActionDefinition,
  type ProjectActionDraft,
  type ProjectActionProcess,
  type ProjectActionRow,
  type ProjectActionRunRecord
} from './projectActionDefinitions';
import {
  startOrReplaceProjectAction,
  stopLiveRunsForAction
} from './projectActionRunner';

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

class ProjectActionsStore {
  hydrated = $state(false);
  activated = $state(false);
  activeRoot = $state<string | null>(null);
  projectName = $state('');
  definitions = $state<ProjectActionDefinition[]>([]);
  runs = $state<Record<string, ProjectActionRunRecord>>({});
  processes = $state<ProjectActionProcess[]>([]);
  loading = $state(false);
  error = $state<string | null>(null);
  unavailableReason = $state<string | null>(null);
  notice = $state<string | null>(null);
  busyIds = $state<Record<string, boolean>>({});
  shortcutsPaused = $state(false);

  #requestId = 0;
  #reads = createAbortScope();
  #disposed = false;

  get rows(): ProjectActionRow[] {
    return buildProjectActionRows(this.definitions, this.runs, this.processes);
  }

  get running(): ProjectActionRow[] {
    return this.rows.filter((row) => row.state === 'running' || row.state === 'starting');
  }

  isBusy(actionId: string): boolean {
    return this.busyIds[actionId] === true;
  }

  setShortcutsPaused(paused: boolean): void {
    this.shortcutsPaused = paused;
  }

  #setBusy(actionId: string, busy: boolean): void {
    const next = { ...this.busyIds };
    if (busy) next[actionId] = true;
    else delete next[actionId];
    this.busyIds = next;
  }

  setContext(input: { activeRoot: string | null; projectName?: string }): void {
    this.#disposed = false;
    this.activeRoot = input.activeRoot;
    this.projectName = (input.projectName ?? '').trim() || folderName(input.activeRoot);
  }

  syncFromPreferences(): void {
    if (!preferencesStore.loaded) return;
    const rawDefs = preferencesStore.get(PREFERENCE_KEYS.projectActions);
    const rawRuns = preferencesStore.get(PREFERENCE_KEYS.projectActionRuns);
    const definitions = parseProjectActionDefinitions(rawDefs);
    const known = new Set(definitions.map((definition) => definition.id));
    const runs: Record<string, ProjectActionRunRecord> = {};
    for (const run of parseProjectActionRuns(rawRuns)) {
      if (!known.has(run.stackId)) continue;
      runs[run.ownedId] = run;
    }
    this.definitions = definitions;
    this.runs = runs;
    this.hydrated = true;
  }

  activate(input: { activeRoot: string | null; projectName?: string }): void {
    this.#disposed = false;
    this.setContext(input);
    this.syncFromPreferences();
    if (!this.activated) {
      this.activated = true;
      void this.refresh();
    }
  }

  async #persistDefinitions(): Promise<boolean> {
    try {
      await preferencesStore.set(
        PREFERENCE_KEYS.projectActions,
        toPersistedDefinitions(this.definitions)
      );
      return true;
    } catch {
      this.notice = STORAGE_WRITE_FAILED_MESSAGE;
      return false;
    }
  }

  async #persistRuns(): Promise<boolean> {
    try {
      await preferencesStore.set(
        PREFERENCE_KEYS.projectActionRuns,
        toPersistedRuns(Object.values(this.runs))
      );
      return true;
    } catch {
      this.notice = STORAGE_WRITE_FAILED_MESSAGE;
      return false;
    }
  }

  #projectsToScan(): ProjectScanTarget[] {
    const paths = new Set<string>();
    for (const definition of this.definitions) {
      const path = definition.cwd.trim();
      if (path) paths.add(path);
    }
    return [...paths].map((path) => ({ id: path, name: folderName(path) || path, path }));
  }

  async refresh(): Promise<void> {
    if (this.#disposed) return;
    const ticket = ++this.#requestId;
    const signal = this.#reads.next();
    this.loading = true;
    this.error = null;
    this.unavailableReason = null;

    try {
      await this.#reconcileLiveTerminals(signal);
      if (signal.aborted || this.#disposed || ticket !== this.#requestId) return;

      const projects = this.#projectsToScan();
      if (projects.length === 0) {
        this.processes = [];
        this.loading = false;
        return;
      }

      const processes = await fetchListeningProcesses(projects);
      if (signal.aborted || this.#disposed || ticket !== this.#requestId) return;
      this.processes = processes;
      this.loading = false;
    } catch (err) {
      if (signal.aborted || this.#disposed || ticket !== this.#requestId || isSocketAbort(err)) {
        return;
      }
      this.loading = false;
      if (err instanceof BackendGapError) {
        this.processes = [];
        this.unavailableReason =
          'Listening-port detection is not wired in the .NET backend yet (processes/listRuntimeContexts). Commands run and stream output live.';
        return;
      }
      this.error = `Could not read running processes: ${describeError(err)}`;
    }
  }

  async #reconcileLiveTerminals(signal: AbortSignal): Promise<void> {
    const activeRuns = Object.values(this.runs).filter((run) => !run.exited);
    if (activeRuns.length === 0) return;
    const terminals = await listProjectActionTerminals({ signal });
    if (signal.aborted || this.#disposed) return;

    const byId = new Map(terminals.map((info) => [info.id, info]));
    let changed = false;
    const nextRuns: Record<string, ProjectActionRunRecord> = { ...this.runs };

    for (const run of activeRuns) {
      const live = byId.get(run.ownedId);
      if (!live) {
        nextRuns[run.ownedId] = { ...run, exited: true, exitCode: null, signal: null };
        changed = true;
      } else if (live.exitCode !== null && live.exitCode !== undefined) {
        nextRuns[run.ownedId] = { ...run, exited: true, exitCode: live.exitCode, signal: null };
        changed = true;
      }
    }

    if (changed) {
      this.runs = nextRuns;
      await this.#persistRuns();
    }
  }

  async addAction(draft: ProjectActionDraft): Promise<ProjectActionDefinition | null> {
    const problem = describeProjectActionProblem(draft);
    if (problem) {
      this.notice = problem;
      return null;
    }
    const definition = buildProjectActionFromDraft(mintProjectActionId(), draft);
    const before = this.definitions;
    this.definitions = [...this.definitions, definition];
    this.notice = null;
    if (!(await this.#persistDefinitions())) {
      this.definitions = before;
      return null;
    }
    return definition;
  }

  async updateAction(
    actionId: string,
    draft: ProjectActionDraft
  ): Promise<ProjectActionDefinition | null> {
    const existing = this.definitions.find((definition) => definition.id === actionId);
    if (!existing) {
      this.notice = 'That run configuration is no longer saved.';
      return null;
    }
    const problem = describeProjectActionProblem(draft);
    if (problem) {
      this.notice = problem;
      return null;
    }
    const updated = buildProjectActionFromDraft(existing.id, draft);
    const before = this.definitions;
    this.definitions = this.definitions.map((definition) =>
      definition.id === actionId ? updated : definition
    );
    this.notice = null;
    if (!(await this.#persistDefinitions())) {
      this.definitions = before;
      return null;
    }
    return updated;
  }

  async removeAction(actionId: string): Promise<void> {
    try {
      await stopLiveRunsForAction(this.runs, actionId, {
        stopTerminal: stopProjectActionTerminal,
        isAbortError: isSocketAbort
      });
    } catch {
      // Best-effort stop before removing the saved definition.
    }
    this.definitions = this.definitions.filter((definition) => definition.id !== actionId);
    const nextRuns: Record<string, ProjectActionRunRecord> = {};
    for (const run of Object.values(this.runs)) {
      if (run.stackId === actionId) continue;
      nextRuns[run.ownedId] = run;
    }
    this.runs = nextRuns;
    await this.#persistDefinitions();
    await this.#persistRuns();
  }

  async startAction(actionId: string): Promise<void> {
    if (this.isBusy(actionId) || this.#disposed) return;
    const definition = this.definitions.find((item) => item.id === actionId);
    if (!definition) return;

    this.#setBusy(actionId, true);
    this.error = null;
    try {
      // Stop any live PTY for this action before spawning a replacement over `.NET` `/socket/terminal`.
      // If `dispose()` fires while `startTerminal` is in flight, `startOrReplaceProjectAction`
      // immediately closes the newly created PTY best-effort so no command is orphaned.
      const result = await startOrReplaceProjectAction(definition, () => this.runs, {
        startTerminal: startProjectActionTerminal,
        stopTerminal: stopProjectActionTerminal,
        isAbortError: isSocketAbort,
        isCancelled: () => this.#disposed
      });
      if (!result) return;
      if (this.#disposed) {
        try {
          await stopProjectActionTerminal(result.info.id);
        } catch {
          // Best-effort cleanup if disposed right as start returned.
        }
        return;
      }

      this.runs = result.nextRuns;
      await this.#persistRuns();
      if (this.activated) {
        await this.refresh();
      }
    } catch (err) {
      if (!this.#disposed && !isSocketAbort(err)) {
        this.error = `Could not start "${definition.name}": ${describeError(err)}`;
      }
    } finally {
      this.#setBusy(actionId, false);
    }
  }

  async stopAction(actionId: string): Promise<void> {
    if (this.isBusy(actionId)) return;
    const definition = this.definitions.find((item) => item.id === actionId);
    const run = Object.values(this.runs).find((item) => item.stackId === actionId);
    if (!run) return;

    this.#setBusy(actionId, true);
    this.error = null;
    try {
      await stopProjectActionTerminal(run.ownedId);
      if (this.#disposed) return;
      await this.recordExit(run.ownedId, { exitCode: 0, signal: null });
      await this.refresh();
    } catch (err) {
      if (!this.#disposed && !isSocketAbort(err)) {
        this.error = `Could not stop "${definition?.name ?? 'this run configuration'}": ${describeError(err)}`;
      }
    } finally {
      this.#setBusy(actionId, false);
    }
  }

  async stopExternalProcess(pid: number, expectedCommand?: string): Promise<void> {
    try {
      await killListeningProcess(pid, expectedCommand);
    } catch (err) {
      if (err instanceof BackendGapError) {
        this.notice = err.message;
        return;
      }
      this.error = `Could not stop process ${pid}: ${describeError(err)}`;
    }
  }

  async openActionSession(ownedId: string): Promise<void> {
    const run = this.runs[ownedId];
    const definition = run ? this.definitions.find((item) => item.id === run.stackId) : null;
    try {
      // Standalone rail run-sessions are not wired in .NET yet; check via typed backendGap.
      await createRunSession({
        stackId: run?.stackId ?? ownedId,
        cwd: definition?.cwd ?? '',
        script: definition?.script ?? '',
        title: definition?.name ?? 'Run'
      });
      workbenchNavigationStore.jumpToSession({ id: ownedId, title: definition?.name ?? null });
    } catch (err) {
      if (err instanceof BackendGapError) {
        this.notice =
          'Standalone run sessions in the session rail are not wired in the .NET backend yet (sessions/createRunSession); live output streams below.';
        return;
      }
      this.error = describeError(err);
    }
  }

  async recordExit(
    ownedId: string,
    outcome: { exitCode: number | null; signal: string | null }
  ): Promise<boolean> {
    const existing = this.runs[ownedId];
    if (!existing) return false;
    if (existing.exited && existing.exitCode === outcome.exitCode && existing.signal === outcome.signal) {
      return false;
    }
    this.runs = {
      ...this.runs,
      [ownedId]: {
        ...existing,
        exited: true,
        exitCode: outcome.exitCode,
        signal: outcome.signal
      }
    };
    await this.#persistRuns();
    return true;
  }

  clearNotice(): void {
    this.notice = null;
  }

  /**
   * Cancels in-flight panel read polls when the Run tab is hidden without marking the
   * shared store disposed, so global saved shortcuts keep working from other tabs.
   */
  deactivate(): void {
    this.activated = false;
    this.shortcutsPaused = false;
    this.#reads.dispose();
    this.#reads = createAbortScope();
    this.loading = false;
  }

  dispose(): void {
    this.#disposed = true;
    this.deactivate();
  }
}

export const projectActionsStore = new ProjectActionsStore();

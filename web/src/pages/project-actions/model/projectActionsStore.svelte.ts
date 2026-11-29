/**
 * Svelte 5 runes store for Project Actions (the Run tab of the right panel).
 *
 * Persists definitions and run records through `.NET` `preferences` (`preferencesStore`),
 * creates standalone Run sessions via `sessions/createRunSession`, spawns and stops
 * local or remote (`workbox-test`) command terminals over `/socket/terminal`,
 * discovers live listening TCP ports via `processes/listRuntimeContexts`, and safely
 * terminates verified PIDs via `processes/kill`.
 *
 * ZERO IDLE POLLING: nothing runs on a timer; process discovery only runs when the Run tab
 * is activated, on explicit refresh, or right after a start/stop/kill/exit, and cancels
 * immediately when the Run tab is hidden (`deactivate()`).
 */

import { isSocketAbort } from '@/shared/api';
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
  buildProjectActionFromDraft,
  buildProjectActionRows,
  commandWithEnv,
  describeProjectActionProblem,
  folderName,
  isInsideRoot,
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
import { persistProjectActionPreference } from './projectActionPersistence';
import {
  startOrReplaceProjectAction,
  stopLiveRunsForAction
} from './projectActionRunner';

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function normalizeMachine(machine: string | null | undefined): string | null {
  const clean = (machine ?? '').trim();
  return clean && clean !== 'local' ? clean : null;
}

class ProjectActionsStore {
  hydrated = $state(false);
  activated = $state(false);
  activeRoot = $state<string | null>(null);
  activeMachine = $state<string | null>(null);
  activeSessionId = $state<string | null>(null);
  activeProjectId = $state<string | null>(null);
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

  setContext(input: {
    activeRoot: string | null;
    projectName?: string;
    machine?: string | null;
    sessionId?: string | null;
    projectId?: string | null;
  }): void {
    this.#disposed = false;
    this.activeRoot = input.activeRoot;
    this.activeMachine = normalizeMachine(input.machine);
    this.activeSessionId = input.sessionId ?? null;
    this.activeProjectId = input.projectId ?? null;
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

  activate(input: {
    activeRoot: string | null;
    projectName?: string;
    machine?: string | null;
    sessionId?: string | null;
    projectId?: string | null;
  }): void {
    const prevKey = `${this.activeMachine ?? 'local'}:${this.activeRoot ?? ''}`;
    this.#disposed = false;
    this.setContext(input);
    this.syncFromPreferences();
    const nextKey = `${this.activeMachine ?? 'local'}:${this.activeRoot ?? ''}`;
    if (!this.activated || prevKey !== nextKey) {
      this.activated = true;
      void this.refresh();
    }
  }

  #persist(key: (typeof PREFERENCE_KEYS)[keyof typeof PREFERENCE_KEYS], value: unknown): Promise<boolean> {
    return persistProjectActionPreference({
      write: () => preferencesStore.set(key, value),
      isAbortError: isSocketAbort,
      getNotice: () => this.notice,
      setNotice: (next) => {
        this.notice = next;
      }
    });
  }

  #persistDefinitions(): Promise<boolean> {
    return this.#persist(PREFERENCE_KEYS.projectActions, toPersistedDefinitions(this.definitions));
  }

  #persistRuns(): Promise<boolean> {
    return this.#persist(PREFERENCE_KEYS.projectActionRuns, toPersistedRuns(Object.values(this.runs)));
  }

  #projectIdFor(cwd: string, targetMachine: string | null): string | null {
    if (!this.activeProjectId || !this.activeRoot) return null;
    if (targetMachine !== this.activeMachine) return null;
    return isInsideRoot(cwd, this.activeRoot) ? this.activeProjectId : null;
  }

  #machineForDefinition(definition: ProjectActionDefinition): string | null {
    const explicit = normalizeMachine(definition.machine);
    if (explicit) return explicit;
    if (this.activeMachine && this.activeRoot && isInsideRoot(definition.cwd, this.activeRoot)) {
      return this.activeMachine;
    }
    return null;
  }

  #projectsToScanByMachine(): Array<{ machine: string | null; projects: ProjectScanTarget[] }> {
    const byMachine = new Map<string, Set<string>>();
    for (const definition of this.definitions) {
      const path = definition.cwd.trim();
      if (!path) continue;
      const key = this.#machineForDefinition(definition) ?? '';
      let paths = byMachine.get(key);
      if (!paths) {
        paths = new Set<string>();
        byMachine.set(key, paths);
      }
      paths.add(path);
    }

    const groups: Array<{ machine: string | null; projects: ProjectScanTarget[] }> = [];
    for (const [key, paths] of byMachine) {
      groups.push({
        machine: key || null,
        projects: [...paths].map((path) => ({ id: path, name: folderName(path) || path, path }))
      });
    }
    return groups;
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

      const groups = this.#projectsToScanByMachine();
      if (groups.length === 0) {
        this.processes = [];
        this.loading = false;
        return;
      }

      const collected: ProjectActionProcess[] = [];
      let firstError: string | null = null;
      for (const group of groups) {
        if (signal.aborted || this.#disposed || ticket !== this.#requestId) return;
        try {
          const found = await fetchListeningProcesses(group.projects, {
            machine: group.machine,
            session: group.machine && group.machine === this.activeMachine ? this.activeSessionId : null,
            signal,
            key: `processes:list:${group.machine ?? 'local'}`
          });
          collected.push(...found);
        } catch (err) {
          if (signal.aborted || this.#disposed || ticket !== this.#requestId || isSocketAbort(err)) {
            return;
          }
          firstError ??= describeError(err);
        }
      }
      if (signal.aborted || this.#disposed || ticket !== this.#requestId) return;
      this.processes = collected;
      this.loading = false;
      if (firstError && collected.length === 0) {
        this.error = `Could not read running processes: ${firstError}`;
      }
    } catch (err) {
      if (signal.aborted || this.#disposed || ticket !== this.#requestId || isSocketAbort(err)) {
        return;
      }
      this.loading = false;
      this.error = `Could not read running processes: ${describeError(err)}`;
    }
  }

  async #reconcileLiveTerminals(signal: AbortSignal): Promise<void> {
    const activeRuns = Object.values(this.runs).filter((run) => !run.exited);
    if (activeRuns.length === 0) return;

    const byId = new Map<string, { id: string; exitCode?: number | null }>();
    const checkedOwners = new Set<string>();
    let needsGlobalList = false;

    for (const run of activeRuns) {
      if (run.sessionId) {
        if (checkedOwners.has(run.sessionId)) continue;
        checkedOwners.add(run.sessionId);
        try {
          const listed = await listProjectActionTerminals({ owner: run.sessionId, signal });
          if (signal.aborted || this.#disposed) return;
          for (const info of listed) byId.set(info.id, info);
        } catch (err) {
          if (signal.aborted || this.#disposed || isSocketAbort(err)) return;
          // Remote host may be temporarily offline; leave this run unchanged rather than marking it exited.
          byId.set(run.ownedId, { id: run.ownedId, exitCode: null });
        }
      } else {
        needsGlobalList = true;
      }
    }

    if (needsGlobalList) {
      try {
        const listed = await listProjectActionTerminals({ signal });
        if (signal.aborted || this.#disposed) return;
        for (const info of listed) byId.set(info.id, info);
      } catch (err) {
        if (signal.aborted || this.#disposed || isSocketAbort(err)) return;
        return;
      }
    }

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
    if (this.activated) {
      void this.refresh();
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
      const targetMachine = this.#machineForDefinition(definition);
      const result = await startOrReplaceProjectAction(definition, () => this.runs, {
        startTerminal: async (cwd, cmd) => {
          const created = await createRunSession({
            stackId: definition.id,
            cwd,
            script: cmd,
            title: definition.name,
            machine: targetMachine,
            session: targetMachine && targetMachine === this.activeMachine ? this.activeSessionId : null,
            projectId: this.#projectIdFor(cwd, targetMachine)
          });
          const terminal = await startProjectActionTerminal(cwd, cmd, {
            owner: created.sessionId
          });
          return {
            id: terminal.id,
            exitCode: terminal.exitCode ?? null,
            sessionId: created.sessionId,
            machine: created.machine ?? targetMachine
          };
        },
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

  async stopExternalProcess(
    pid: number,
    expectedCommand?: string,
    machine?: string | null
  ): Promise<void> {
    this.error = null;
    const targetMachine = normalizeMachine(machine);
    try {
      const outcome = await killListeningProcess(pid, expectedCommand, {
        machine: targetMachine,
        session: targetMachine && targetMachine === this.activeMachine ? this.activeSessionId : null
      });
      if (this.#disposed) return;
      this.notice = outcome.message;
      if (outcome.ok) {
        await this.refresh();
      }
    } catch (err) {
      if (!this.#disposed && !isSocketAbort(err)) {
        this.error = `Could not stop process ${pid}: ${describeError(err)}`;
      }
    }
  }

  async openActionSession(ownedId: string): Promise<void> {
    const run = this.runs[ownedId];
    const definition = run ? this.definitions.find((item) => item.id === run.stackId) : null;
    this.error = null;

    if (run?.sessionId) {
      workbenchNavigationStore.jumpToSession({
        id: run.sessionId,
        machine: run.machine ?? null,
        title: definition?.name ?? null
      });
      return;
    }

    const cwd = (definition?.cwd ?? this.activeRoot ?? '').trim();
    if (!cwd) {
      this.notice = 'Pick a folder for this action before opening it as a session.';
      return;
    }
    const targetMachine = definition ? this.#machineForDefinition(definition) : this.activeMachine;
    try {
      const created = await createRunSession({
        stackId: run?.stackId ?? ownedId,
        cwd,
        script: definition ? commandWithEnv(definition.script, definition.env) : '',
        title: definition?.name ?? 'Run',
        machine: targetMachine,
        session: targetMachine && targetMachine === this.activeMachine ? this.activeSessionId : null,
        projectId: this.#projectIdFor(cwd, targetMachine)
      });
      if (this.#disposed) return;
      if (run) {
        this.runs = {
          ...this.runs,
          [ownedId]: {
            ...run,
            sessionId: created.sessionId,
            machine: created.machine ?? targetMachine
          }
        };
        await this.#persistRuns();
      }
      workbenchNavigationStore.jumpToSession({
        id: created.sessionId,
        machine: created.machine ?? targetMachine,
        title: created.title
      });
    } catch (err) {
      if (!this.#disposed && !isSocketAbort(err)) {
        this.error = describeError(err);
      }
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
   * Cancels in-flight panel read calls when the Run tab is hidden without marking the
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

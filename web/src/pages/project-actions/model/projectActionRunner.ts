/**
 * Pure lifecycle helper for starting and stopping Project Action command terminals
 * without leaking a prior live `.NET` PTY when an action is re-triggered or removed.
 */

import {
  commandWithEnv,
  type ProjectActionDefinition,
  type ProjectActionRunRecord
} from './projectActionDefinitions.ts';

export interface StartedTerminalInfo {
  id: string;
  exitCode?: number | null;
  sessionId?: string | null;
  machine?: string | null;
}

export interface ProjectActionTerminalOps {
  startTerminal(cwd: string, command: string): Promise<StartedTerminalInfo>;
  stopTerminal(terminalId: string): Promise<void>;
  isAbortError(error: unknown): boolean;
  isCancelled?: () => boolean;
  now?: () => number;
}

/**
 * Stops every still-running terminal owned by `actionId` before replacing or removing it.
 * Tolerates a terminal that already exited on the backend, while rethrowing aborts so
 * callers do not spawn a leaked replacement after cancellation.
 */
export async function stopLiveRunsForAction(
  runs: Record<string, ProjectActionRunRecord>,
  actionId: string,
  ops: Pick<ProjectActionTerminalOps, 'stopTerminal' | 'isAbortError'>
): Promise<void> {
  const liveRuns = Object.values(runs).filter(
    (run) => run.stackId === actionId && !run.exited
  );
  for (const run of liveRuns) {
    try {
      await ops.stopTerminal(run.ownedId);
    } catch (err) {
      if (ops.isAbortError(err)) throw err;
      // Prior terminal may have exited already; continue cleanly.
    }
  }
}

/**
 * Starts `definition` on a fresh local command terminal after closing any existing
 * live terminal for the same action so repeated triggers never leak a `.NET` PTY.
 * If `ops.isCancelled()` becomes true while starting, closes any newly spawned terminal
 * best-effort and returns `null` so no orphaned command PTY is left running.
 */
export async function startOrReplaceProjectAction(
  definition: ProjectActionDefinition,
  currentRuns: () => Record<string, ProjectActionRunRecord>,
  ops: ProjectActionTerminalOps
): Promise<{
  info: StartedTerminalInfo;
  nextRuns: Record<string, ProjectActionRunRecord>;
} | null> {
  await stopLiveRunsForAction(currentRuns(), definition.id, ops);
  if (ops.isCancelled?.()) return null;

  const command = commandWithEnv(definition.script, definition.env);
  const info = await ops.startTerminal(definition.cwd, command);
  if (ops.isCancelled?.()) {
    try {
      await ops.stopTerminal(info.id);
    } catch {
      // Best-effort cleanup of an action terminal started concurrently with dispose().
    }
    return null;
  }

  const nextRuns: Record<string, ProjectActionRunRecord> = {};
  for (const run of Object.values(currentRuns())) {
    if (run.stackId === definition.id) continue;
    nextRuns[run.ownedId] = run;
  }
  const record: ProjectActionRunRecord = {
    ownedId: info.id,
    stackId: definition.id,
    startedAt: (ops.now ?? Date.now)(),
    exited: info.exitCode !== null && info.exitCode !== undefined,
    exitCode: info.exitCode ?? null,
    signal: null
  };
  if (info.sessionId) record.sessionId = info.sessionId;
  if (info.machine && info.machine !== 'local') record.machine = info.machine;
  nextRuns[info.id] = record;

  return { info, nextRuns };
}

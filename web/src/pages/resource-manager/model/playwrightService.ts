/**
 * playwrightService.ts — imperative backend calls for the Playwright processes card.
 */
import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  isMissingCommandError,
  killAllPlaywrightSessions,
  killPlaywrightSession,
  listPlaywrightSessions,
  PROBE_PGID
} from '../api/resourceManagerSocket.ts';
import {
  applyPlaywrightGroups,
  beginPlaywrightLoad,
  beginStopAll,
  beginStopSession,
  buildPlaywrightGroups,
  describeCleanupOutcome,
  failPlaywrightLoad,
  finishStop,
  markPerSessionStopSupported,
  markPerSessionStopUnsupported,
  markPlaywrightActivated,
  markPlaywrightUnavailable,
  playwrightState,
  resetPlaywright
} from './playwrightStore.svelte.ts';

const DESKTOP_ONLY = 'This runs in the desktop app only.';
const NO_PER_SESSION_STOP =
  'This desktop build can only stop every Playwright session at once. Use “Stop all Playwright”.';

let loadedOnce = false;
let scope = createAbortScope();

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export function activatePlaywright(): void {
  markPlaywrightActivated();
  if (loadedOnce) return;
  loadedOnce = true;
  void refreshPlaywright();
}

export async function refreshPlaywright(): Promise<void> {
  const ticket = beginPlaywrightLoad();
  const signal = scope.next();
  try {
    const sessions = await listPlaywrightSessions(signal);
    if (signal.aborted) return;
    if (sessions === null) {
      markPlaywrightUnavailable(ticket, DESKTOP_ONLY);
      return;
    }
    applyPlaywrightGroups(ticket, buildPlaywrightGroups(sessions));
    await probePerSessionStop(signal);
  } catch (error) {
    if (signal.aborted) return;
    if (error instanceof BackendGapError) {
      markPlaywrightUnavailable(ticket, error.message);
      return;
    }
    failPlaywrightLoad(ticket, `Could not read Playwright processes: ${describeError(error)}`);
  }
}

export function resetPlaywrightActivation(): void {
  loadedOnce = false;
  scope.dispose();
  scope = createAbortScope();
  resetPlaywright();
}

export async function stopPlaywrightSession(pgid: number): Promise<void> {
  beginStopSession(pgid);
  const signal = scope.next();
  try {
    const result = await killPlaywrightSession(pgid, signal);
    if (signal.aborted) return;
    if (result === null) {
      finishStop(DESKTOP_ONLY);
      return;
    }
    markPerSessionStopSupported();
    finishStop(describeCleanupOutcome(result));
  } catch (error) {
    if (signal.aborted) return;
    if (isMissingCommandError(error)) {
      markPerSessionStopUnsupported();
      finishStop(NO_PER_SESSION_STOP);
      return;
    }
    finishStop(`Could not stop that session: ${describeError(error)}`);
  }
  await refreshPlaywright();
}

export async function stopAllPlaywright(): Promise<void> {
  beginStopAll();
  const signal = scope.next();
  try {
    const result = await killAllPlaywrightSessions(signal);
    if (signal.aborted) return;
    if (result === null) {
      finishStop(DESKTOP_ONLY);
      return;
    }
    finishStop(describeCleanupOutcome(result));
  } catch (error) {
    if (signal.aborted) return;
    finishStop(`Could not stop Playwright: ${describeError(error)}`);
  }
  await refreshPlaywright();
}

async function probePerSessionStop(signal: AbortSignal): Promise<void> {
  if (playwrightState.perSessionStopSupported !== 'unknown') return;
  try {
    const result = await killPlaywrightSession(PROBE_PGID, signal);
    if (signal.aborted) return;
    if (result !== null) markPerSessionStopSupported();
  } catch (error) {
    if (signal.aborted) return;
    if (isMissingCommandError(error)) markPerSessionStopUnsupported();
    else markPerSessionStopSupported();
  }
}

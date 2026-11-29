/**
 * playwrightStore.svelte.ts — state for the "Playwright processes" card.
 */
import type {
  PlaywrightCleanupResult,
  PlaywrightProcessInfo,
  PlaywrightSessionInfo
} from './playwrightTypes.ts';

export type PlaywrightKind = 'browser' | 'daemon' | 'server' | 'mcp' | 'other';

export interface PlaywrightProcessRow {
  pid: number;
  name: string;
  kind: PlaywrightKind;
  kindLabel: string;
  ageSeconds: number | null;
  ageLabel: string;
  commandLine: string;
}

export interface PlaywrightGroup {
  pgid: number;
  kind: PlaywrightKind;
  kindLabel: string;
  explanation: string;
  pids: number[];
  processCount: number;
  ageSeconds: number | null;
  ageLabel: string;
  processes: PlaywrightProcessRow[];
}

export function parseProcessElapsed(elapsed: string | null | undefined): number | null {
  const text = (elapsed ?? '').trim();
  if (!text) return null;

  const [days, clock] = text.includes('-') ? text.split('-', 2) : ['0', text];
  const dayCount = Number(days);
  if (!Number.isFinite(dayCount) || dayCount < 0) return null;

  const parts = clock.split(':');
  if (parts.length > 3) return null;
  let seconds = 0;
  for (const part of parts) {
    if (!/^\d+$/.test(part)) return null;
    seconds = seconds * 60 + Number(part);
  }
  return dayCount * 86400 + seconds;
}

export function describeAge(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) {
    return 'unknown age';
  }
  if (seconds < 60) return 'less than a minute';
  if (seconds < 3600) return plural(Math.floor(seconds / 60), 'minute');
  if (seconds < 86400) return plural(Math.floor(seconds / 3600), 'hour');
  return plural(Math.floor(seconds / 86400), 'day');
}

function plural(value: number, singular: string, many = `${singular}s`): string {
  return `${value} ${value === 1 ? singular : many}`;
}

export function playwrightKindOf(process: { label?: string | null }): PlaywrightKind {
  const label = (process?.label ?? '').toLowerCase();
  if (label.includes('browser')) return 'browser';
  if (label.includes('daemon')) return 'daemon';
  if (label.includes('mcp')) return 'mcp';
  if (label.includes('server')) return 'server';
  return 'other';
}

export function describePlaywrightKind(kind: PlaywrightKind): string {
  if (kind === 'browser') return "Playwright's own browser";
  if (kind === 'daemon') return "Playwright's test-runner daemon";
  if (kind === 'server') return "Playwright's command-line server";
  if (kind === 'mcp') return "Playwright's browser-control server for agents";
  return 'A Playwright helper process';
}

export function explainPlaywrightKind(kind: PlaywrightKind): string {
  if (kind === 'browser') {
    return 'A Chrome or Chromium window Playwright started with its own throwaway profile. It is not the Chrome you browse in.';
  }
  if (kind === 'daemon') {
    return 'The background helper the Playwright test runner keeps alive between runs.';
  }
  if (kind === 'server') {
    return 'The Playwright command-line server a test run or a script connected to.';
  }
  if (kind === 'mcp') {
    return 'The server an agent uses to drive a browser through Playwright.';
  }
  return 'A process the desktop app recognised as belonging to Playwright.';
}

function groupKind(kinds: PlaywrightKind[]): PlaywrightKind {
  for (const candidate of ['daemon', 'server', 'mcp', 'other'] as PlaywrightKind[]) {
    if (kinds.includes(candidate)) return candidate;
  }
  return kinds.includes('browser') ? 'browser' : 'other';
}

function toProcessRow(process: PlaywrightProcessInfo): PlaywrightProcessRow {
  const kind = playwrightKindOf(process);
  const ageSeconds = parseProcessElapsed(process.elapsed);
  return {
    pid: process.pid,
    name: process.name || 'process',
    kind,
    kindLabel: describePlaywrightKind(kind),
    ageSeconds,
    ageLabel: describeAge(ageSeconds),
    commandLine: process.args || process.command || ''
  };
}

function makeGroup(
  pgid: number,
  processes: PlaywrightProcessRow[],
  fallbackKind: PlaywrightKind,
  fallbackPids: number[]
): PlaywrightGroup {
  const pids = (processes.length > 0 ? processes.map((row) => row.pid) : [...fallbackPids]).sort(
    (left, right) => left - right
  );
  const kind = processes.length > 0 ? groupKind(processes.map((row) => row.kind)) : fallbackKind;
  const ages = processes
    .map((row) => row.ageSeconds)
    .filter((value): value is number => value !== null);
  const ageSeconds = ages.length > 0 ? Math.max(...ages) : null;

  return {
    pgid,
    kind,
    kindLabel: describePlaywrightKind(kind),
    explanation: explainPlaywrightKind(kind),
    pids,
    processCount: pids.length,
    ageSeconds,
    ageLabel: describeAge(ageSeconds),
    processes: [...processes].sort((left, right) => left.pid - right.pid)
  };
}

export function groupPlaywrightProcesses(processes: PlaywrightProcessInfo[]): PlaywrightGroup[] {
  const byPgid = new Map<number, PlaywrightProcessRow[]>();
  for (const process of processes ?? []) {
    const rows = byPgid.get(process.pgid) ?? [];
    rows.push(toProcessRow(process));
    byPgid.set(process.pgid, rows);
  }

  return [...byPgid.entries()]
    .sort(([left], [right]) => left - right)
    .map(([pgid, rows]) => makeGroup(pgid, rows, 'other', []));
}

export function buildPlaywrightGroups(sessions: PlaywrightSessionInfo[]): PlaywrightGroup[] {
  return (sessions ?? [])
    .map((session) =>
      makeGroup(
        session.pgid,
        (session.processes ?? []).map(toProcessRow),
        playwrightKindOf(session),
        session.pids ?? []
      )
    )
    .sort((left, right) => left.pgid - right.pgid);
}

export function summarizePlaywrightGroups(groups: PlaywrightGroup[]): string {
  if (!groups || groups.length === 0) return '';
  const processCount = groups.reduce((total, group) => total + group.processCount, 0);
  const ages = groups
    .map((group) => group.ageSeconds)
    .filter((value): value is number => value !== null);
  const parts = [plural(groups.length, 'session'), plural(processCount, 'process', 'processes')];
  if (ages.length > 0) parts.push(`oldest ${describeAge(Math.max(...ages))}`);
  return parts.join(', ');
}

export function describeCleanupOutcome(result: PlaywrightCleanupResult): string {
  const stoppedGroups = result?.terminatedPgids?.length ?? 0;
  const stoppedProcesses = result?.terminatedPids?.length ?? 0;
  const failures = result?.failedPgids ?? [];

  if (stoppedGroups === 0 && failures.length === 0) {
    return 'Nothing was running, so nothing was stopped.';
  }

  const sentences: string[] = [];
  if (stoppedGroups > 0) {
    sentences.push(
      `Stopped ${plural(stoppedGroups, 'session')} (${plural(
        stoppedProcesses,
        'process',
        'processes'
      )}).`
    );
  }
  if (failures.length > 0) {
    const reasons = [...new Set(failures.map((failure) => failure.message).filter(Boolean))];
    sentences.push(
      `${plural(failures.length, 'process', 'processes')} could not be stopped: ${reasons.join(
        '; '
      )}`
    );
  }
  return sentences.join(' ');
}

export type PerSessionStopSupport = 'unknown' | 'yes' | 'no';

export const playwrightState = $state<{
  activated: boolean;
  groups: PlaywrightGroup[];
  loading: boolean;
  error: string | null;
  unavailableReason: string | null;
  requestId: number;
  loadedAt: number | null;
  stoppingPgid: number | null;
  stoppingAll: boolean;
  busy: boolean;
  lastResult: string | null;
  perSessionStopSupported: PerSessionStopSupport;
}>({
  activated: false,
  groups: [],
  loading: false,
  error: null,
  unavailableReason: null,
  requestId: 0,
  loadedAt: null,
  stoppingPgid: null,
  stoppingAll: false,
  busy: false,
  lastResult: null,
  perSessionStopSupported: 'unknown'
});

export function markPlaywrightActivated(): void {
  playwrightState.activated = true;
}

export function beginPlaywrightLoad(): number {
  playwrightState.requestId += 1;
  playwrightState.loading = true;
  playwrightState.error = null;
  playwrightState.unavailableReason = null;
  return playwrightState.requestId;
}

export function isCurrentPlaywrightRequest(requestId: number): boolean {
  return playwrightState.requestId === requestId;
}

export function applyPlaywrightGroups(requestId: number, groups: PlaywrightGroup[]): boolean {
  if (playwrightState.requestId !== requestId) return false;
  playwrightState.groups = groups;
  playwrightState.loading = false;
  playwrightState.error = null;
  playwrightState.unavailableReason = null;
  playwrightState.loadedAt = Date.now();
  return true;
}

export function failPlaywrightLoad(requestId: number, message: string): boolean {
  if (playwrightState.requestId !== requestId) return false;
  playwrightState.loading = false;
  playwrightState.error = message;
  return true;
}

export function markPlaywrightUnavailable(requestId: number, reason: string): boolean {
  if (playwrightState.requestId !== requestId) return false;
  playwrightState.groups = [];
  playwrightState.loading = false;
  playwrightState.error = null;
  playwrightState.unavailableReason = reason;
  return true;
}

export function beginStopSession(pgid: number): void {
  playwrightState.stoppingPgid = pgid;
  playwrightState.stoppingAll = false;
  playwrightState.busy = true;
  playwrightState.lastResult = null;
}

export function beginStopAll(): void {
  playwrightState.stoppingPgid = null;
  playwrightState.stoppingAll = true;
  playwrightState.busy = true;
  playwrightState.lastResult = null;
}

export function finishStop(message: string | null): void {
  playwrightState.stoppingPgid = null;
  playwrightState.stoppingAll = false;
  playwrightState.busy = false;
  playwrightState.lastResult = message;
}

export function markPerSessionStopUnsupported(): void {
  playwrightState.perSessionStopSupported = 'no';
}

export function markPerSessionStopSupported(): void {
  playwrightState.perSessionStopSupported = 'yes';
}

export function resetPlaywright(): void {
  playwrightState.activated = false;
  playwrightState.groups = [];
  playwrightState.loading = false;
  playwrightState.error = null;
  playwrightState.unavailableReason = null;
  playwrightState.requestId += 1;
  playwrightState.loadedAt = null;
  playwrightState.stoppingPgid = null;
  playwrightState.stoppingAll = false;
  playwrightState.busy = false;
  playwrightState.lastResult = null;
  playwrightState.perSessionStopSupported = 'unknown';
}

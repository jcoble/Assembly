/**
 * The Agents panel's view model.
 * Projects child helper sessions and provider-native subagents from .NET SessionDirectory,
 * Engine `sessions` stream, and `agents/listSubagents`.
 */
import type { EngineItem } from '@/shared/api';
import type { SessionSummary } from '@/entities/session';

export type AgentStatus = 'working' | 'waiting' | 'done' | 'failed' | 'disconnected' | 'stopped' | 'idle';

export const AGENT_STATUS_WORD: Record<AgentStatus, string> = {
  working: 'Working',
  waiting: 'Needs you',
  done: 'Done',
  failed: 'Failed',
  disconnected: 'Disconnected',
  stopped: 'Stopped',
  idle: 'Idle'
};

export const AGENT_STATUS_TONE = {
  working: 'live',
  waiting: 'attention',
  done: 'good',
  failed: 'bad',
  disconnected: 'neutral',
  stopped: 'neutral',
  idle: 'neutral'
} as const satisfies Record<AgentStatus, 'live' | 'attention' | 'good' | 'bad' | 'neutral'>;

export interface NativeSubagentSource {
  childId: string;
  itemId?: string;
  title: string;
  description?: string | null;
  state: string;
  stopReason?: string | null;
  error?: string | null;
  seq: number;
  updatedAtMs: number;
  provider?: string | null;
}

export interface EngineMirrorMachineHint {
  name: string;
  engine?: string | null;
}

/**
 * Resolves a session or child machine identifier (typically a saved route name such as
 * `"workbox-test"`) to a verified remote Engine mirror machine ID suitable for
 * `engineStreamStore.watchScope` / Engine queries.
 *
 * Refuses to return raw unmapped route names (which cause `"Unknown mirror machine"` errors on
 * `engine/sub` and reactive churn); returns `null` when local, empty, or not yet mapped.
 */
export function resolveEngineMirrorMachine(params: {
  candidate: string | null | undefined;
  localMachine: string | null | undefined;
  resolvedByRoute: ReadonlyMap<string, string> | Readonly<Record<string, string>>;
  machines?: readonly EngineMirrorMachineHint[];
}): string | null {
  const raw = (params.candidate ?? '').trim();
  const local = (params.localMachine ?? '').trim();
  if (!raw || raw === 'local' || (local && raw === local)) {
    return null;
  }

  const readRoute = (route: string): string | undefined =>
    params.resolvedByRoute instanceof Map
      ? params.resolvedByRoute.get(route)
      : (params.resolvedByRoute as Readonly<Record<string, string>>)[route];

  const mapped = (readRoute(raw) ?? '').trim();
  if (mapped && mapped !== 'local' && mapped !== local) {
    return mapped;
  }

  const knownValues =
    params.resolvedByRoute instanceof Map
      ? params.resolvedByRoute.values()
      : Object.values(params.resolvedByRoute);
  for (const engineId of knownValues) {
    const trimmed = (engineId ?? '').trim();
    if (trimmed && trimmed === raw && trimmed !== 'local' && trimmed !== local) {
      return trimmed;
    }
  }

  for (const entry of params.machines ?? []) {
    const engineId = (entry.engine ?? '').trim();
    if (!engineId || engineId === 'local' || (local && engineId === local)) continue;
    if (entry.name === raw || engineId === raw) {
      return engineId;
    }
  }

  return null;
}

export interface AgentActivityRow {
  childId: string;
  label: string;
  status: AgentStatus;
  activity: string;
  messageCount: number | null;
  logPath: string | null;
  updatedAtMs: number;
  seq?: number;
  machine: string | null;
  provider: string | null;
  branch: string | null;
  isHelper: boolean;
}

const ACTIVITY_LINE_LIMIT = 80;

const WORKING_STATES = new Set(['active', 'running', 'in_progress', 'in-progress', 'working', 'started', 'interrupting']);
const DONE_STATES = new Set(['completed', 'complete', 'done', 'finished', 'succeeded', 'success', 'settled', 'ended']);
const FAILED_STATES = new Set(['failed', 'failure', 'error', 'errored']);
const STOPPED_STATES = new Set(['cancelled', 'canceled', 'stopped']);

export function agentStatus(state: string): AgentStatus {
  const normalized = state.trim().toLowerCase();
  if (WORKING_STATES.has(normalized)) return 'working';
  if (DONE_STATES.has(normalized)) return 'done';
  if (FAILED_STATES.has(normalized)) return 'failed';
  if (normalized === 'disconnected' || normalized === 'lost') return 'disconnected';
  if (STOPPED_STATES.has(normalized)) return 'stopped';
  if (normalized === 'waiting-approval' || normalized === 'waiting-input' || normalized === 'waiting' || normalized === 'needs_me' || normalized === 'requires_action') {
    return 'waiting';
  }
  return 'idle';
}

export function nativeSubagentStatus(
  sub: Pick<NativeSubagentSource, 'state' | 'stopReason' | 'error'>
): AgentStatus {
  const state = (sub.state ?? '').trim().toLowerCase();
  const stopReason = (sub.stopReason ?? '').trim().toLowerCase();
  if (state === 'running' || state === 'in_progress' || state === 'started') return 'working';
  if (state === 'requires_action') return 'waiting';
  if (sub.error && sub.error.trim().length > 0) return 'failed';
  if (stopReason === 'error' || stopReason === 'failed') return 'failed';
  if (stopReason === 'cancelled' || stopReason === 'canceled' || stopReason === 'stopped') return 'stopped';
  if (state === 'idle') return 'done';
  return agentStatus(state);
}

export function nativeSubagentLabel(
  sub: Pick<NativeSubagentSource, 'childId' | 'title' | 'description'>
): string {
  const title = (sub.title ?? '').trim();
  if (title) return title;
  const description = (sub.description ?? '').trim();
  if (description) return description;
  const shortId = sub.childId.trim().slice(0, 8);
  return shortId ? `Sub-agent (${shortId})` : 'Sub-agent';
}

function firstLine(text: string): string {
  const line = text.replace(/<[^>]*>/g, ' ').replace(/\s+/g, ' ').trim();
  return line.length > ACTIVITY_LINE_LIMIT ? `${line.slice(0, ACTIVITY_LINE_LIMIT - 1).trimEnd()}…` : line;
}

function parseTimestampMs(raw: string | number | null | undefined): number {
  if (typeof raw === 'number' && Number.isFinite(raw)) return raw;
  if (typeof raw === 'string' && raw.length > 0) {
    const parsed = Date.parse(raw);
    if (!Number.isNaN(parsed)) return parsed;
  }
  return 0;
}

export function agentActivityRowsFromSources(params: {
  parentSessionId: string;
  sessions: readonly SessionSummary[];
  engineChildren: readonly EngineItem[];
  nativeSubagents?: readonly NativeSubagentSource[];
  parentMachine?: string | null;
  waitingSessionIds: ReadonlySet<string>;
  localMachine: string | null;
}): AgentActivityRow[] {
  const {
    parentSessionId,
    sessions,
    engineChildren,
    nativeSubagents = [],
    parentMachine = null,
    waitingSessionIds,
    localMachine
  } = params;
  const byId = new Map<string, AgentActivityRow>();

  for (const session of sessions) {
    if (session.parentSessionId !== parentSessionId) continue;
    const baseStatus = agentStatus(session.status ?? 'idle');
    const status: AgentStatus =
      waitingSessionIds.has(session.id) && baseStatus !== 'done' && baseStatus !== 'failed'
        ? 'waiting'
        : baseStatus;
    const activity = firstLine(
      [session.provider, session.branch].filter(Boolean).join(' · ')
    );
    byId.set(session.id, {
      childId: session.id,
      label: session.title || session.id,
      status,
      activity,
      messageCount: null,
      logPath: null,
      updatedAtMs: parseTimestampMs(session.updatedAt),
      machine: session.machine ?? null,
      provider: session.provider ?? null,
      branch: session.branch ?? null,
      isHelper: true
    });
  }

  const normalizedParentMachine =
    parentMachine && parentMachine !== localMachine && parentMachine !== 'local'
      ? parentMachine
      : null;

  for (const item of engineChildren) {
    const v = item.value;
    const childId = item.key.id;
    const existing = byId.get(childId);
    const activityState = typeof v.activityState === 'string' ? v.activityState : '';
    const stateStr = typeof v.state === 'string' ? v.state : 'idle';
    const rawState = activityState && activityState !== 'idle' ? activityState : stateStr;
    const baseStatus = agentStatus(rawState);
    const status: AgentStatus =
      waitingSessionIds.has(childId) && baseStatus !== 'done' && baseStatus !== 'failed'
        ? 'waiting'
        : baseStatus;
    const title = typeof v.title === 'string' && v.title ? v.title : existing?.label ?? childId;
    const provider = typeof v.provider === 'string' && v.provider ? v.provider : existing?.provider ?? null;
    const model = typeof v.model === 'string' && v.model ? v.model : null;
    const branch = typeof v.branch === 'string' && v.branch ? v.branch : existing?.branch ?? null;
    const updatedAtMs =
      typeof v.updatedMs === 'number' && Number.isFinite(v.updatedMs)
        ? v.updatedMs
        : existing?.updatedAtMs ?? 0;
    // Keep the stable route name (from SessionDirectory or parent) when known so targetMachine
    // does not flip between route name and Engine machine UUID while AgentTranscriptView is open.
    const fallbackEngineMachine =
      item.key.machine && item.key.machine !== localMachine && item.key.machine !== 'local'
        ? item.key.machine
        : null;
    const machine = existing?.machine ?? normalizedParentMachine ?? fallbackEngineMachine;

    byId.set(childId, {
      childId,
      label: title,
      status,
      activity: firstLine([provider, model, branch].filter(Boolean).join(' · ')) || existing?.activity || '',
      messageCount: existing?.messageCount ?? null,
      logPath: null,
      updatedAtMs,
      machine,
      provider,
      branch,
      isHelper: true
    });
  }

  for (const sub of nativeSubagents) {
    const childId = (sub.childId ?? '').trim();
    if (!childId || byId.has(childId)) continue;
    const label = nativeSubagentLabel(sub);
    const status = nativeSubagentStatus(sub);
    const desc = (sub.description ?? '').trim();
    const err = (sub.error ?? '').trim();
    const provider = (sub.provider ?? '').trim() || null;
    const activityParts: string[] = [];
    if (err) activityParts.push(err);
    if (desc && desc !== label) activityParts.push(desc);
    if (provider) activityParts.push(provider);

    byId.set(childId, {
      childId,
      label,
      status,
      activity: firstLine(activityParts.join(' · ')),
      messageCount: null,
      logPath: null,
      updatedAtMs: typeof sub.updatedAtMs === 'number' && Number.isFinite(sub.updatedAtMs) ? sub.updatedAtMs : 0,
      seq: sub.seq,
      machine: normalizedParentMachine,
      provider,
      branch: null,
      isHelper: false
    });
  }

  return [...byId.values()].sort(
    (left, right) => right.updatedAtMs - left.updatedAtMs || (right.seq ?? 0) - (left.seq ?? 0)
  );
}

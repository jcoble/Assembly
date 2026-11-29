/**
 * The Agents panel's view model.
 * Projects child helper sessions and subagents from .NET SessionDirectory & Engine `sessions` stream.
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

export interface AgentActivityRow {
  childId: string;
  label: string;
  status: AgentStatus;
  activity: string;
  messageCount: number | null;
  logPath: string | null;
  updatedAtMs: number;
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
  if (normalized === 'waiting-approval' || normalized === 'waiting-input' || normalized === 'waiting' || normalized === 'needs_me') {
    return 'waiting';
  }
  return 'idle';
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
  waitingSessionIds: ReadonlySet<string>;
  localMachine: string | null;
}): AgentActivityRow[] {
  const { parentSessionId, sessions, engineChildren, waitingSessionIds, localMachine } = params;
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
    const machine =
      item.key.machine && item.key.machine !== localMachine && item.key.machine !== 'local'
        ? item.key.machine
        : existing?.machine ?? null;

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

  return [...byId.values()].sort((left, right) => right.updatedAtMs - left.updatedAtMs);
}

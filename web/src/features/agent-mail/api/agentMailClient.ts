/**
 * Typed .NET WebSocket adapter for Agent Mail (`messages/{page,count,body}`).
 */

import { fetchAgentMailBody, fetchAgentMailCount, fetchAgentMailPage } from '@/shared/api';
import {
  mapWireMessagePage,
  type AgentMailCut,
  type AgentMailPageResult,
  type AgentMailQueryFilter
} from '../model/agentMailRecords';

export async function listAgentMailPage(
  filter: AgentMailQueryFilter,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<AgentMailPageResult> {
  const args: Record<string, unknown> = {
    search: filter.search ?? '',
    sort: filter.sort ?? 'time',
    limit: Math.min(200, Math.max(1, filter.limit ?? 100))
  };
  if (filter.session && filter.session.machine && filter.session.id) {
    args.session = { machine: filter.session.machine, id: filter.session.id };
  }
  if (filter.runId && filter.runMachine) {
    args.runId = filter.runId;
    args.runMachine = filter.runMachine;
  }
  if (filter.status) {
    args.status = filter.status;
  }
  if (filter.machine) {
    args.machine = filter.machine;
  }
  if (filter.after) {
    args.after = filter.after;
  }
  const raw = await fetchAgentMailPage(args, options);
  return mapWireMessagePage(raw);
}

export async function countAgentMailUnread(
  args: {
    session: { machine: string; id: string };
    seenCuts: AgentMailCut[];
    machine?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ count: number; cut: AgentMailCut[] }> {
  const payload: Record<string, unknown> = {
    session: args.session,
    seenCuts: args.seenCuts
  };
  if (args.machine) payload.machine = args.machine;
  const raw = await fetchAgentMailCount(payload, options);
  const count = typeof raw.count === 'number' && Number.isFinite(raw.count) ? raw.count : 0;
  const cutRaw = Array.isArray(raw.cut) ? raw.cut : [];
  const cut: AgentMailCut[] = [];
  for (const entry of cutRaw) {
    if (!entry || typeof entry !== 'object') continue;
    const obj = entry as Record<string, unknown>;
    if (typeof obj.machine === 'string' && typeof obj.through === 'number') {
      cut.push({
        machine: obj.machine,
        through: obj.through,
        at: obj.at ?? null,
        generation: typeof obj.generation === 'number' ? obj.generation : null
      });
    }
  }
  return { count, cut };
}

export async function readAgentMailBody(
  args: { messageId: string; machine: string },
  options: { signal?: AbortSignal } = {}
): Promise<string | null> {
  const raw = await fetchAgentMailBody(args, options);
  if (raw && typeof raw === 'object' && typeof (raw as Record<string, unknown>).text === 'string') {
    return (raw as Record<string, unknown>).text as string;
  }
  return null;
}

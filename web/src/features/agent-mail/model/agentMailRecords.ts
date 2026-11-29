/**
 * Domain records and .NET wire mappers for Agent Mail (`messages/*` RPCs).
 */

export type AgentMailReceipt = 'queued' | 'held' | 'delivered' | 'next_turn' | 'failed' | 'expired';

export type AgentMailSort = 'time' | 'sender' | 'receiver';

export type AgentMailStatusFilter =
  | 'all'
  | 'queued'
  | 'held'
  | 'delivered_to_turn'
  | 'next_turn'
  | 'failed';

export interface AgentMailCut {
  machine: string;
  through: number;
  at?: unknown;
  generation?: number | null;
}

export interface AgentMailItem {
  id: string;
  machine: string;
  originMachine: string;
  storageMachine: string;
  storageId: string;
  senderMachine: string;
  fromSessionId: string | null;
  fromOwnedId: string;
  senderName: string;
  recipientMachine: string;
  toSessionId: string;
  toOwnedId: string;
  receiver: string;
  runMachine: string | null;
  runId: string | null;
  createdAtMs: number;
  kind: string;
  state: string;
  delivery: string;
  receipt: AgentMailReceipt;
  reason: string | null;
  body: string;
  bodyAvailable: boolean;
  bodyLoaded: boolean;
}

export interface AgentMailPageResult {
  items: AgentMailItem[];
  next: string | null;
  cut: AgentMailCut[];
  missingMachines: string[];
}

export interface AgentMailQueryFilter {
  session?: { machine: string; id: string } | null;
  runMachine?: string | null;
  runId?: string | null;
  machine?: string | null;
  status?: Exclude<AgentMailStatusFilter, 'all'> | null;
  search?: string;
  sort?: AgentMailSort;
  after?: string | null;
  limit?: number;
}

export function normalizeAgentMailReceipt(state: string, delivery: string): AgentMailReceipt {
  const s = state.trim().toLowerCase();
  const d = delivery.trim().toLowerCase();
  if (s === 'delivered_to_turn' || s === 'delivered' || d === 'delivered') return 'delivered';
  if (s === 'failed' || d === 'failed') return 'failed';
  if (s === 'expired' || d === 'expired') return 'expired';
  if (s === 'held') return 'held';
  if (s === 'next_turn') return 'next_turn';
  return 'queued';
}

export function formatAgentMailReceiptLabel(receipt: AgentMailReceipt): string {
  switch (receipt) {
    case 'next_turn':
      return 'next turn';
    default:
      return receipt;
  }
}

function asString(value: unknown, fallback = ''): string {
  return typeof value === 'string' ? value : fallback;
}

function asNullableString(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null;
}

function asNumber(value: unknown, fallback = 0): number {
  return typeof value === 'number' && Number.isFinite(value) ? value : fallback;
}

export function mapWireMessageDisplay(raw: Record<string, unknown>): AgentMailItem {
  const key = (raw.key && typeof raw.key === 'object' ? raw.key : {}) as Record<string, unknown>;
  const storage = (raw.storage && typeof raw.storage === 'object' ? raw.storage : {}) as Record<string, unknown>;
  const originMachine = asString(key.originMachine, asString(raw.originMachine, 'local'));
  const id = asString(key.id, asString(raw.id));
  const storageMachine = asString(storage.machine, originMachine);
  const storageId = asString(storage.id, id);
  const senderMachine = asString(raw.senderMachine, originMachine);
  const fromSessionId = asNullableString(raw.fromSessionId);
  const recipientMachine = asString(raw.recipientMachine, storageMachine);
  const toSessionId = asString(raw.toSessionId);
  const runMachine = asNullableString(raw.runMachine);
  const runId = asNullableString(raw.runId);
  const kind = asString(raw.kind, 'agent');
  const state = asString(raw.state, 'queued');
  const delivery = asString(raw.delivery, '');
  const senderName = asString(raw.senderName, fromSessionId ?? (runId ? `Workflow ${runId}` : 'Agent'));
  const receiver = asString(raw.receiverName, toSessionId || 'Session');

  const fromOwnedId = fromSessionId
    ? `${senderMachine}:${fromSessionId}`
    : runId
      ? `workflow:${runId}`
      : `${senderMachine}:${kind}`;

  return {
    id,
    machine: storageMachine,
    originMachine,
    storageMachine,
    storageId,
    senderMachine,
    fromSessionId,
    fromOwnedId,
    senderName,
    recipientMachine,
    toSessionId,
    toOwnedId: `${recipientMachine}:${toSessionId}`,
    receiver,
    runMachine,
    runId,
    createdAtMs: asNumber(raw.createdMs, Date.now()),
    kind,
    state,
    delivery,
    receipt: normalizeAgentMailReceipt(state, delivery),
    reason: asNullableString(raw.reason),
    body: asString(raw.preview),
    bodyAvailable: raw.bodyAvailable !== false,
    bodyLoaded: false
  };
}

export function mapWireMessagePage(raw: Record<string, unknown>): AgentMailPageResult {
  const itemsRaw = Array.isArray(raw.items) ? raw.items : [];
  const items: AgentMailItem[] = [];
  for (const entry of itemsRaw) {
    if (entry && typeof entry === 'object') {
      items.push(mapWireMessageDisplay(entry as Record<string, unknown>));
    }
  }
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
  const missingMachines = Array.isArray(raw.missingMachines)
    ? raw.missingMachines.filter((item): item is string => typeof item === 'string')
    : [];
  return {
    items,
    next: typeof raw.next === 'string' && raw.next.length > 0 ? raw.next : null,
    cut,
    missingMachines
  };
}

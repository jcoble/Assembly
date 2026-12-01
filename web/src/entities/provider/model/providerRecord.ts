/**
 * Generic ACP-adapter-first provider record.
 * Zero provider-name branching: all display names, glyphs, capabilities, models,
 * and sign-in states come from backend Engine `providers` stream and `machines/agents`.
 */

import type { EngineItem, MachineAgentDto } from '@/shared/api';

export interface ProviderModelChoice {
  id: string;
  name: string;
}

export interface ProviderSignInMethod {
  methodId: string;
  name: string;
  kind: string;
}

export interface ProviderFactsRecord {
  provider: string;
  name: string;
  adapter: string;
  version: string | null;
  installation: string;
  auth: string;
  problem: string | null;
  models: ProviderModelChoice[];
  methods: ProviderSignInMethod[];
  checkedMs: number | null;
}

export interface ProviderRecord {
  id: string;
  entityId: string;
  machine: string;
  displayName: string;
  authState: string;
  installation: string;
  installed: boolean;
  adapter: string | null;
  adapterVersion: string | null;
  models: ProviderModelChoice[];
  methods: ProviderSignInMethod[];
  reason: string | null;
  checkedMs: number | null;
  icon?: string | null;
  accountContext?: string | null;
  targetId?: string | null;
  version: number;
  facts: ProviderFactsRecord | null;
  raw: Record<string, unknown>;
}

export function providerDisplayName(agentId: string): string {
  return agentId
    .trim()
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map((part) => `${part[0]?.toUpperCase() ?? ''}${part.slice(1)}`)
    .join(' ');
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function parseProviderFacts(raw: unknown): ProviderFactsRecord | null {
  let obj: unknown = raw;
  if (typeof raw === 'string' && raw.trim()) {
    try {
      obj = JSON.parse(raw);
    } catch {
      return null;
    }
  }
  if (!isRecord(obj)) return null;

  const models: ProviderModelChoice[] = [];
  if (Array.isArray(obj.models)) {
    for (const entry of obj.models) {
      if (!isRecord(entry) || typeof entry.id !== 'string') continue;
      models.push({
        id: entry.id,
        name: typeof entry.name === 'string' && entry.name.trim() ? entry.name : entry.id
      });
    }
  }

  const methods: ProviderSignInMethod[] = [];
  if (Array.isArray(obj.methods)) {
    for (const entry of obj.methods) {
      if (!isRecord(entry) || typeof entry.methodId !== 'string') continue;
      methods.push({
        methodId: entry.methodId,
        name: typeof entry.name === 'string' ? entry.name : entry.methodId,
        kind: typeof entry.kind === 'string' ? entry.kind : 'agent'
      });
    }
  }

  return {
    provider: typeof obj.provider === 'string' ? obj.provider : '',
    name: typeof obj.name === 'string' ? obj.name : '',
    adapter: typeof obj.adapter === 'string' ? obj.adapter : '',
    version: typeof obj.version === 'string' ? obj.version : null,
    installation: typeof obj.installation === 'string' ? obj.installation : 'unknown',
    auth: typeof obj.auth === 'string' ? obj.auth : 'unknown',
    problem: typeof obj.problem === 'string' ? obj.problem : null,
    models,
    methods,
    checkedMs: typeof obj.checkedMs === 'number' ? obj.checkedMs : null
  };
}

function resolveInstalled(raw: Record<string, unknown>, facts: ProviderFactsRecord | null): boolean {
  if (typeof raw.installed === 'boolean') return raw.installed;
  const status = typeof raw.installation === 'string' ? raw.installation : facts?.installation;
  if (status === 'installed') return true;
  if (status === 'not_installed' || status === 'notInstalled') return false;
  return false;
}

export function toProviderRecord(item: EngineItem): ProviderRecord {
  const v = item.value;
  const facts = parseProviderFacts(v.factsJson ?? v.facts_json ?? v.facts);
  const id = typeof v.provider === 'string' && v.provider.trim() ? v.provider : item.key.id;
  const name =
    (typeof v.displayName === 'string' && v.displayName.trim() ? v.displayName : null) ??
    (facts?.name && facts.name.trim() ? facts.name : null) ??
    providerDisplayName(id);
  const authState =
    typeof v.authState === 'string'
      ? v.authState
      : typeof v.auth_state === 'string'
        ? v.auth_state
        : (facts?.auth ?? 'unknown');
  const installation =
    typeof v.installation === 'string' ? v.installation : (facts?.installation ?? 'unknown');
  const installed = resolveInstalled(v, facts);
  const reason =
    typeof v.reason === 'string' && v.reason.trim()
      ? v.reason
      : facts?.problem && facts.problem.trim()
        ? facts.problem
        : null;
  const checkedMs =
    typeof v.checkedMs === 'number'
      ? v.checkedMs
      : typeof v.checked_ms === 'number'
        ? v.checked_ms
        : (facts?.checkedMs ?? null);

  return {
    id,
    entityId: item.key.id,
    machine: item.key.machine,
    displayName: name,
    authState,
    installation,
    installed,
    adapter: facts?.adapter || null,
    adapterVersion: facts?.version ?? null,
    models: facts?.models ?? [],
    methods: facts?.methods ?? [],
    reason,
    checkedMs,
    icon: typeof v.icon === 'string' ? v.icon : null,
    accountContext:
      typeof v.accountContext === 'string'
        ? v.accountContext
        : typeof v.account_context === 'string'
          ? v.account_context
          : null,
    targetId:
      typeof v.targetId === 'string'
        ? v.targetId
        : typeof v.configurationTargetId === 'string'
          ? v.configurationTargetId
          : null,
    version: item.version,
    facts,
    raw: v
  };
}

export interface ProviderSignInOperation {
  id: string;
  machine: string;
  provider: string;
  accountContext: string;
  methodId: string | null;
  state: string;
  reason: string | null;
  version: number;
  active: boolean;
}

export function isSignInOperationActive(state: string): boolean {
  return state === 'starting' || state === 'waiting_for_person' || state === 'finishing';
}

export function providerTargetIdForAgent(agent: Pick<ProviderCatalogAgent, 'id' | 'accountContext' | 'providerTargetId'>): string {
  const explicit = agent.providerTargetId?.trim();
  if (explicit) return explicit;
  return `${agent.id}/${agent.accountContext ?? ''}`;
}

export function toProviderSignInOperation(item: EngineItem): ProviderSignInOperation | null {
  if (item.key.kind !== 'sign_in') return null;
  const v = item.value;
  const provider = typeof v.provider === 'string' ? v.provider : '';
  const state = typeof v.state === 'string' ? v.state : '';
  if (!provider || !state) return null;
  const accountContext =
    typeof v.accountContext === 'string'
      ? v.accountContext
      : typeof v.account_context === 'string'
        ? v.account_context
        : '';
  const methodId =
    typeof v.methodId === 'string'
      ? v.methodId
      : typeof v.method_id === 'string'
        ? v.method_id
        : null;
  const reason = typeof v.reason === 'string' && v.reason.trim() ? v.reason : null;
  return {
    id: item.key.id,
    machine: item.key.machine,
    provider,
    accountContext,
    methodId,
    state,
    reason,
    version: item.version,
    active: isSignInOperationActive(state)
  };
}

export type ProviderCatalogAgent = MachineAgentDto;

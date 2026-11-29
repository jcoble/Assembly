/**
 * Generic ACP-adapter-first provider record.
 * Zero provider-name branching: all display names, glyphs, capabilities, and sign-in states
 * come from backend Engine `providers` stream and `machines/agents`.
 */

import type { EngineItem, MachineAgentDto } from '@/shared/api';

export interface ProviderRecord {
  id: string;
  machine: string;
  displayName: string;
  authState: string;
  installed: boolean;
  icon?: string | null;
  accountContext?: string | null;
  targetId?: string | null;
  version: number;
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

export function toProviderRecord(item: EngineItem): ProviderRecord {
  const v = item.value;
  const id = typeof v.provider === 'string' ? v.provider : item.key.id;
  const name = typeof v.displayName === 'string' && v.displayName.trim() ? v.displayName : providerDisplayName(id);
  const authState = typeof v.authState === 'string' ? v.authState : (typeof v.auth_state === 'string' ? v.auth_state : 'unknown');
  const installed = Boolean(v.installed ?? v.installation);
  return {
    id,
    machine: item.key.machine,
    displayName: name,
    authState,
    installed,
    icon: typeof v.icon === 'string' ? v.icon : null,
    accountContext: typeof v.accountContext === 'string' ? v.accountContext : null,
    targetId: typeof v.targetId === 'string' ? v.targetId : null,
    version: item.version,
    raw: v
  };
}

export type ProviderCatalogAgent = MachineAgentDto;

/**
 * unifiedProviders.ts — Pure workspace-wide provider projection across This Mac + all
 * saved remote machines. Enforces strict `machine.engine` gating (never falling back to
 * `machine.name`) and produces zero-jargon summaries with zero hardcoded provider-name branches.
 */

import type { MachineSummary } from '@/entities/machine';
import type { ProviderCatalogAgent, ProviderRecord } from '@/entities/provider';

export type ProviderHostState =
  | 'signed_in'
  | 'ready'
  | 'checking'
  | 'needs_sign_in'
  | 'syncing'
  | 'offline'
  | 'not_installed'
  | 'error';

export type UnifiedProviderTone = 'good' | 'attention' | 'bad' | 'neutral';

export interface UnifiedProviderHost {
  machineName: string;
  label: string;
  isLocal: boolean;
  connected: boolean;
  /** Live mirrored Engine machine ID. Strictly `null` if offline or not yet mirrored. */
  engineMachine: string | null;
  entityId: string | null;
  accountContext: string;
  adapterLabel: string | null;
  adapterVersion: string | null;
  record: ProviderRecord | null;
  state: ProviderHostState;
  stateLabel: string;
  reason: string | null;
}

export interface UnifiedProviderEntry {
  id: string;
  name: string;
  icon: string | null;
  enabled: boolean;
  summaryText: string;
  summaryTone: UnifiedProviderTone;
  models: string[];
  hosts: UnifiedProviderHost[];
  /** First connected host that needs sign-in (for 1-click inline Sign in CTA). */
  needsSignInHost: UnifiedProviderHost | null;
  /** Preferred connected host for signing in even when status is unverified. */
  defaultSignInHost: UnifiedProviderHost | null;
}

export interface UnifiedProvidersInput {
  localEngineMachine: string | null;
  machines: readonly MachineSummary[];
  records: readonly ProviderRecord[];
  agentsByMachine: Readonly<Record<string, readonly ProviderCatalogAgent[]>>;
  localInstalledAdapters: Readonly<Record<string, string>>;
  disabledIds: ReadonlySet<string>;
}

function fallbackDisplayName(id: string): string {
  return id
    .trim()
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map((part) => `${part[0]?.toUpperCase() ?? ''}${part.slice(1)}`)
    .join(' ');
}

function targetIdForAgent(
  agent: Pick<ProviderCatalogAgent, 'id' | 'accountContext' | 'providerTargetId'>
): string {
  const explicit = agent.providerTargetId?.trim();
  if (explicit) return explicit;
  return `${agent.id}/${agent.accountContext ?? ''}`;
}

function matchAdapterVersion(
  providerId: string,
  adapters: Readonly<Record<string, string>>
): { name: string | null; version: string | null } {
  if (providerId in adapters) {
    return { name: providerId, version: adapters[providerId] };
  }
  const prefix = `${providerId.toLowerCase()}-`;
  const hit = Object.entries(adapters).find(([key]) => key.toLowerCase().startsWith(prefix));
  return hit ? { name: hit[0], version: hit[1] } : { name: null, version: null };
}

function classifyHostState(
  isLocal: boolean,
  connected: boolean,
  engineMachine: string | null,
  record: ProviderRecord | null
): { state: ProviderHostState; label: string } {
  if (!isLocal && !connected) {
    return { state: 'offline', label: 'Offline · will sync on connect' };
  }
  if (!engineMachine) {
    return { state: 'syncing', label: 'Syncing…' };
  }
  if (!record) {
    return { state: 'ready', label: 'Detected' };
  }
  if (record.installation === 'not_installed' || record.installation === 'notInstalled') {
    return { state: 'error', label: 'Not installed' };
  }
  switch (record.authState) {
    case 'signed_in':
    case 'signedIn':
      return { state: 'signed_in', label: 'Signed in' };
    case 'checking':
      return { state: 'checking', label: 'Checking…' };
    case 'needs_sign_in':
    case 'needsSignIn':
      return { state: 'needs_sign_in', label: 'Needs sign-in' };
    case 'could_not_check':
    case 'unsupported':
      return { state: 'error', label: 'Needs attention' };
    case 'unverified':
    default:
      return { state: 'ready', label: 'Ready' };
  }
}

function summarizeProvider(
  enabled: boolean,
  hosts: readonly UnifiedProviderHost[]
): { text: string; tone: UnifiedProviderTone } {
  if (!enabled) {
    return { text: 'Off · hidden from chat', tone: 'neutral' };
  }
  if (hosts.length === 0) {
    return { text: 'Detected', tone: 'neutral' };
  }
  if (hosts.length === 1) {
    const only = hosts[0];
    switch (only.state) {
      case 'signed_in':
        return { text: 'Signed in', tone: 'good' };
      case 'ready':
        return { text: 'Ready', tone: 'neutral' };
      case 'checking':
        return { text: 'Checking…', tone: 'neutral' };
      case 'needs_sign_in':
        return { text: 'Needs sign-in', tone: 'attention' };
      case 'syncing':
        return { text: 'Syncing…', tone: 'neutral' };
      case 'offline':
        return { text: 'Offline', tone: 'neutral' };
      case 'not_installed':
        return { text: 'Not installed', tone: 'neutral' };
      case 'error':
        return { text: 'Needs attention', tone: 'bad' };
    }
  }

  const readyHosts = hosts.filter((h) => h.state === 'signed_in' || h.state === 'ready');
  const signInHosts = hosts.filter((h) => h.state === 'needs_sign_in');
  const offlineHosts = hosts.filter((h) => h.state === 'offline');
  const missingHosts = hosts.filter((h) => h.state === 'not_installed');
  const errorHosts = hosts.filter((h) => h.state === 'error');
  const checkingHosts = hosts.filter((h) => h.state === 'checking' || h.state === 'syncing');

  const parts: string[] = [];
  if (readyHosts.length > 0) {
    const names = readyHosts.map((h) => h.label).join(' & ');
    const allSigned = readyHosts.every((h) => h.state === 'signed_in');
    parts.push(`${allSigned ? 'Signed in' : 'Ready'} on ${names}`);
  }
  if (signInHosts.length > 0) {
    parts.push(`Sign in on ${signInHosts.map((h) => h.label).join(', ')}`);
  }
  if (missingHosts.length > 0) {
    parts.push(`Not on ${missingHosts.map((h) => h.label).join(', ')}`);
  }
  if (offlineHosts.length > 0) {
    parts.push(`${offlineHosts.map((h) => h.label).join(', ')} offline`);
  }
  if (checkingHosts.length > 0 && parts.length === 0) {
    parts.push('Checking…');
  }
  if (errorHosts.length > 0 && parts.length === 0) {
    parts.push(`Needs attention on ${errorHosts.map((h) => h.label).join(', ')}`);
  }

  const tone: UnifiedProviderTone =
    errorHosts.length > 0
      ? 'bad'
      : signInHosts.length > 0
        ? 'attention'
        : readyHosts.some((h) => h.state === 'signed_in')
          ? 'good'
          : 'neutral';

  return { text: parts.join(' · ') || 'Ready', tone };
}

export function buildUnifiedProviders(input: UnifiedProvidersInput): UnifiedProviderEntry[] {
  const remoteMachines = input.machines.filter(
    (m) => !m.local && m.kind !== 'local' && Boolean(m.name)
  );
  const localMachine = input.machines.find((m) => m.local || m.kind === 'local' || !m.name) ?? null;

  interface MachineSlot {
    catalogKey: string;
    machineName: string;
    label: string;
    isLocal: boolean;
    connected: boolean;
    engineMachine: string | null;
    adapters: Readonly<Record<string, string>>;
  }

  const localAdapters: Record<string, string> = { ...input.localInstalledAdapters };
  for (const item of localMachine?.updates ?? []) {
    if (item.kind === 'adapter' && item.current) localAdapters[item.name] = item.current;
  }

  const slots: MachineSlot[] = [
    {
      catalogKey: 'local',
      machineName: 'local',
      label: 'This Mac',
      isLocal: true,
      connected: true,
      engineMachine: input.localEngineMachine,
      adapters: localAdapters
    },
    ...remoteMachines.map((machine) => {
      const remoteAdapters: Record<string, string> = {};
      for (const item of machine.updates ?? []) {
        if (item.kind === 'adapter' && item.current) remoteAdapters[item.name] = item.current;
      }
      const connected = Boolean(machine.connected);
      return {
        catalogKey: machine.name,
        machineName: machine.name,
        label: machine.name,
        isLocal: false,
        connected,
        // Hard invariant: NEVER fall back to `machine.name`; Engine only knows mirrored `machine.engine`.
        engineMachine: connected && machine.engine ? machine.engine : null,
        adapters: remoteAdapters
      };
    })
  ];

  // Collect unique provider IDs across all machines' agents & Engine records.
  const providerIds = new Set<string>();
  for (const slot of slots) {
    for (const agent of input.agentsByMachine[slot.catalogKey] ?? []) {
      providerIds.add(agent.id);
    }
    if (slot.engineMachine) {
      for (const rec of input.records) {
        if (rec.machine === slot.engineMachine) {
          providerIds.add(rec.id);
        }
      }
    }
  }

  const entries: UnifiedProviderEntry[] = [];
  for (const id of [...providerIds].sort((a, b) => a.localeCompare(b))) {
    let displayName = '';
    let icon: string | null = null;
    const modelSet = new Set<string>();
    const hosts: UnifiedProviderHost[] = [];

    for (const slot of slots) {
      const agent = (input.agentsByMachine[slot.catalogKey] ?? []).find((a) => a.id === id) ?? null;
      const record = slot.engineMachine
        ? (input.records.find((r) => r.machine === slot.engineMachine && r.id === id) ?? null)
        : null;

      // Always show saved remotes so users can see remote status, sign in, or install.
      if (!agent && !record) {
        if (!slot.isLocal) {
          hosts.push({
            machineName: slot.machineName,
            label: slot.label,
            isLocal: false,
            connected: slot.connected,
            engineMachine: slot.engineMachine,
            entityId: null,
            accountContext: '',
            adapterLabel: null,
            adapterVersion: null,
            record: null,
            state: !slot.connected ? 'offline' : !slot.engineMachine ? 'syncing' : 'not_installed',
            stateLabel: !slot.connected
              ? 'Offline · will sync on connect'
              : !slot.engineMachine
                ? 'Syncing…'
                : 'Not installed on this machine',
            reason: null
          });
        }
        continue;
      }

      if (!displayName) {
        displayName = record?.displayName?.trim() || agent?.name?.trim() || '';
      }
      if (!icon) {
        icon = record?.icon ?? agent?.icon ?? null;
      }
      for (const m of record?.models ?? []) {
        const label = (m.name || m.id).trim();
        if (label) modelSet.add(label);
      }

      const matched = matchAdapterVersion(id, slot.adapters);
      const adapterVersion = record?.adapterVersion ?? matched.version ?? null;
      const adapterName = record?.adapter?.trim() || matched.name || null;
      const adapterLabel =
        adapterName && adapterVersion
          ? `${adapterName} ${adapterVersion}`
          : (adapterName ?? adapterVersion);

      const entityId = record?.entityId ?? (agent ? targetIdForAgent(agent) : null);
      const accountContext = record?.accountContext ?? agent?.accountContext ?? '';
      const classified = classifyHostState(slot.isLocal, slot.connected, slot.engineMachine, record);

      hosts.push({
        machineName: slot.machineName,
        label: slot.label,
        isLocal: slot.isLocal,
        connected: slot.connected,
        engineMachine: slot.engineMachine,
        entityId,
        accountContext,
        adapterLabel,
        adapterVersion,
        record,
        state: classified.state,
        stateLabel: classified.label,
        reason: record?.reason ?? null
      });
    }

    const enabled = !input.disabledIds.has(id);
    const summary = summarizeProvider(enabled, hosts);
    const needsSignInHost =
      hosts.find((h) => h.state === 'needs_sign_in' && Boolean(h.engineMachine && h.entityId)) ??
      null;
    const defaultSignInHost =
      needsSignInHost ??
      hosts.find((h) => h.isLocal && Boolean(h.engineMachine && h.entityId)) ??
      hosts.find((h) => Boolean(h.engineMachine && h.entityId)) ??
      null;

    entries.push({
      id,
      name: displayName || fallbackDisplayName(id),
      icon,
      enabled,
      summaryText: summary.text,
      summaryTone: summary.tone,
      models: [...modelSet],
      hosts,
      needsSignInHost,
      defaultSignInHost
    });
  }

  return entries;
}

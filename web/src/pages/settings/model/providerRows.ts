/**
 * providerRows.ts — Settings → Plugins and Providers: maps generic ACP provider
 * records from `providerDirectoryStore` (`@/entities/provider`) and `machines/agents`
 * into display rows with ZERO hardcoded provider-name branches.
 */

import {
  providerDisplayName,
  type ProviderCatalogAgent,
  type ProviderRecord
} from '@/entities/provider';

export type ProviderRowTone = 'neutral' | 'good' | 'attention' | 'bad';

export type ProviderRow = {
  id: string;
  entityId: string | null;
  version: number;
  name: string;
  adapter: string;
  state: string;
  tone: ProviderRowTone;
  detail: string;
  models: string[];
  flags: string[];
  checking: boolean;
  canCheck: boolean;
};

export interface ProviderRowInput {
  id: string;
  record?: ProviderRecord | null;
  agent?: ProviderCatalogAgent | null;
  installedAdapterName?: string | null;
  installedVersion?: string | null;
}

function matchInstalledAdapter(
  providerId: string,
  installedAdapters: Readonly<Record<string, string>>
): { name: string | null; version: string | null | undefined } {
  if (providerId in installedAdapters) {
    return { name: providerId, version: installedAdapters[providerId] };
  }
  const prefix = `${providerId.toLowerCase()}-`;
  const match = Object.entries(installedAdapters).find(([key]) =>
    key.toLowerCase().startsWith(prefix)
  );
  if (match) {
    return { name: match[0], version: match[1] };
  }
  return { name: null, version: undefined };
}

function formatProblemReason(reason: string): string {
  return reason.replaceAll('_', ' ');
}

function mapAuthPresentation(
  record: ProviderRecord | null | undefined,
  installedVersion: string | null | undefined
): { state: string; tone: ProviderRowTone; detail: string; checking: boolean } {
  if (!record) {
    if (installedVersion === null) {
      return { state: 'Not installed', tone: 'neutral', detail: '', checking: false };
    }
    return { state: 'Ready', tone: 'neutral', detail: '', checking: false };
  }

  if (record.installation === 'not_installed' || record.installation === 'notInstalled') {
    return {
      state: 'Not installed',
      tone: 'neutral',
      detail: record.reason ? formatProblemReason(record.reason) : '',
      checking: false
    };
  }

  switch (record.authState) {
    case 'checking':
      return { state: 'Checking…', tone: 'neutral', detail: '', checking: true };
    case 'signed_in':
    case 'signedIn':
      return {
        state: 'Ready',
        tone: 'good',
        detail: record.models.length ? '' : 'No models listed',
        checking: false
      };
    case 'needs_sign_in':
    case 'needsSignIn':
      return {
        state: 'Needs sign-in',
        tone: 'attention',
        detail: record.reason ? formatProblemReason(record.reason) : 'Sign in required before running turns.',
        checking: false
      };
    case 'could_not_check':
    case 'unsupported':
      return {
        state: "Couldn't start",
        tone: 'bad',
        detail: record.reason ? formatProblemReason(record.reason) : '',
        checking: false
      };
    case 'unverified':
      return {
        state: 'Ready',
        tone: 'neutral',
        detail: record.models.length ? '' : 'Not verified yet',
        checking: false
      };
    default:
      return {
        state: record.installed ? 'Ready' : 'Checking…',
        tone: 'neutral',
        detail: record.reason ? formatProblemReason(record.reason) : '',
        checking: false
      };
  }
}

export function buildProviderRow(input: ProviderRowInput): ProviderRow {
  const { id, record, agent, installedAdapterName, installedVersion } = input;
  const name =
    record?.displayName?.trim() ||
    agent?.name?.trim() ||
    providerDisplayName(id);

  const adapterName = record?.adapter?.trim() || installedAdapterName?.trim() || id;
  const version = record?.adapterVersion ?? installedVersion ?? null;
  const adapter = version ? `${adapterName} ${version}` : adapterName;

  const auth = mapAuthPresentation(record, installedVersion);
  const models = record ? record.models.map((m) => m.name || m.id) : [];

  const flags: string[] = [];
  if (record?.accountContext) {
    flags.push(`Account: ${record.accountContext}`);
  } else if (agent?.accountContext) {
    flags.push(`Account: ${agent.accountContext}`);
  }
  if (record?.methods.length) {
    flags.push(`Sign-in methods: ${record.methods.map((m) => m.name).join(', ')}`);
  } else {
    flags.push('ACP adapter');
  }

  const entityId =
    record?.entityId ??
    (agent?.accountContext ? `${agent.id}/${agent.accountContext}` : null);

  return {
    id,
    entityId,
    version: record?.version ?? 0,
    name,
    adapter,
    state: auth.state,
    tone: auth.tone,
    detail: auth.detail,
    models,
    flags,
    checking: auth.checking,
    canCheck: Boolean(entityId) && !auth.checking
  };
}

/**
 * Merges Engine `providers` records, `machines/agents` catalog entries, and
 * installed adapter versions into a unified sorted list of generic ACP rows.
 */
export function buildMachineProviderRows(
  records: readonly ProviderRecord[],
  agents: readonly ProviderCatalogAgent[],
  installedAdapters: Readonly<Record<string, string>>
): ProviderRow[] {
  const byId = new Map<string, ProviderRowInput>();

  for (const agent of agents) {
    const matched = matchInstalledAdapter(agent.id, installedAdapters);
    byId.set(agent.id, {
      id: agent.id,
      agent,
      installedAdapterName: matched.name,
      installedVersion: matched.version
    });
  }

  for (const record of records) {
    const existing = byId.get(record.id);
    const matched = matchInstalledAdapter(record.id, installedAdapters);
    byId.set(record.id, {
      id: record.id,
      agent: existing?.agent ?? null,
      record,
      installedAdapterName: existing?.installedAdapterName ?? matched.name,
      installedVersion: existing?.installedVersion ?? matched.version
    });
  }

  return [...byId.values()]
    .sort((a, b) => a.id.localeCompare(b.id))
    .map(buildProviderRow);
}

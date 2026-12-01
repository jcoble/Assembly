/**
 * providerRows.ts — Settings → Plugins and Providers: maps generic ACP provider
 * records from `providerDirectoryStore` (`@/entities/provider`) and `machines/agents`
 * into display rows with ZERO hardcoded provider-name branches.
 */

import type {
  ProviderCatalogAgent,
  ProviderRecord,
  ProviderSignInMethod
} from '@/entities/provider';

function fallbackDisplayName(agentId: string): string {
  return agentId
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

export type ProviderRowTone = 'neutral' | 'good' | 'attention' | 'bad';

export type ProviderRow = {
  id: string;
  entityId: string | null;
  accountContext: string;
  version: number;
  name: string;
  icon: string | null;
  adapter: string;
  adapterVersion: string | null;
  state: string;
  subtitle: string;
  tone: ProviderRowTone;
  detail: string;
  models: string[];
  methods: ProviderSignInMethod[];
  flags: string[];
  checkedMs: number | null;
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
): { state: string; subtitle: string; tone: ProviderRowTone; detail: string; checking: boolean } {
  if (!record) {
    if (installedVersion === null) {
      return {
        state: 'Not installed',
        subtitle: 'Not installed',
        tone: 'neutral',
        detail: '',
        checking: false
      };
    }
    return {
      state: 'Detected',
      subtitle: 'Installed · Sign-in not checked',
      tone: 'neutral',
      detail: '',
      checking: false
    };
  }

  if (record.installation === 'not_installed' || record.installation === 'notInstalled') {
    return {
      state: 'Not installed',
      subtitle: 'Not installed',
      tone: 'neutral',
      detail: record.reason ? formatProblemReason(record.reason) : '',
      checking: false
    };
  }

  switch (record.authState) {
    case 'checking':
      return {
        state: 'Checking…',
        subtitle: 'Checking status…',
        tone: 'neutral',
        detail: '',
        checking: true
      };
    case 'signed_in':
    case 'signedIn':
      return {
        state: 'Ready',
        subtitle: 'Signed in',
        tone: 'good',
        detail: record.models.length ? '' : 'No models listed',
        checking: false
      };
    case 'needs_sign_in':
    case 'needsSignIn':
      return {
        state: 'Needs sign-in',
        subtitle: 'Needs sign-in',
        tone: 'attention',
        detail: record.reason
          ? formatProblemReason(record.reason)
          : 'Sign in required before running turns.',
        checking: false
      };
    case 'could_not_check':
    case 'unsupported':
      return {
        state: "Couldn't start",
        subtitle: "Couldn't check",
        tone: 'bad',
        detail: record.reason ? formatProblemReason(record.reason) : '',
        checking: false
      };
    case 'unverified':
      return {
        state: 'Ready',
        subtitle: record.models.length ? 'Installed · Ready' : 'Installed · Sign-in not checked',
        tone: 'neutral',
        detail: record.models.length ? '' : 'Not verified yet',
        checking: false
      };
    default:
      return {
        state: record.installed ? 'Ready' : 'Checking…',
        subtitle: record.installed ? 'Installed' : 'Checking…',
        tone: 'neutral',
        detail: record.reason ? formatProblemReason(record.reason) : '',
        checking: false
      };
  }
}

export function buildProviderRow(input: ProviderRowInput): ProviderRow {
  const { id, record, agent, installedAdapterName, installedVersion } = input;
  const name =
    record?.displayName?.trim() || agent?.name?.trim() || fallbackDisplayName(id);

  const adapterName = record?.adapter?.trim() || installedAdapterName?.trim() || id;
  const adapterVersion = record?.adapterVersion ?? installedVersion ?? null;
  const adapter = adapterVersion ? `${adapterName} ${adapterVersion}` : adapterName;

  const auth = mapAuthPresentation(record, installedVersion);
  const models = record ? record.models.map((m) => m.name || m.id) : [];
  const methods = record?.methods ?? [];
  const accountContext = record?.accountContext ?? agent?.accountContext ?? '';

  const flags: string[] = [];
  if (accountContext) {
    flags.push(`Account: ${accountContext}`);
  }
  if (methods.length) {
    flags.push(`Sign-in methods: ${methods.map((m) => m.name).join(', ')}`);
  } else {
    flags.push('ACP adapter');
  }

  // Default account context is `""` (empty string) — always resolve `providerTargetId` so Check & Sign in stay enabled.
  const entityId = record?.entityId ?? (agent ? targetIdForAgent(agent) : null);

  return {
    id,
    entityId,
    accountContext,
    version: record?.version ?? 0,
    name,
    icon: record?.icon ?? agent?.icon ?? null,
    adapter,
    adapterVersion,
    state: auth.state,
    subtitle: auth.subtitle,
    tone: auth.tone,
    detail: auth.detail,
    models,
    methods,
    flags,
    checkedMs: record?.checkedMs ?? null,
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

/**
 * unifiedProviders.ts — Pure workspace-wide provider projection across the local computer +
 * all saved remote machines, merging `providers/catalog`, `provider_ops`, `providers/detectNow`,
 * `machines/agents`, and Engine `providers` stream with zero provider-name branches.
 */

import type { MachineSummary } from '@/entities/machine';
import type { ProviderCatalogAgent, ProviderRecord } from '@/entities/provider';
import type {
  OpenAiCompatibleConfigDto,
  ProviderCatalogRecipeDto,
  ProviderDetectionDto,
  ProviderPolicyDto,
  ProviderProvisionOpDto
} from '@/shared/api';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';
import {
  buildAggregateOp,
  classifyHost,
  hostOpRunning,
  isHostInstalledState
} from './unifiedProviderHelpers.ts';
import { buildHeaderCtaAndSummary, isHostPausedInPolicy } from './unifiedProviderSummary.ts';

export type ProviderHostState =
  | 'signed_in'
  | 'ready'
  | 'checking'
  | 'needs_sign_in'
  | 'syncing'
  | 'offline'
  | 'not_installed'
  | 'detected'
  | 'installing'
  | 'paused_sync'
  | 'cli_missing'
  | 'adapter_missing'
  | 'node_missing'
  | 'cli_outdated'
  | 'region_blocked'
  | 'custom_path_missing'
  | 'error';

export type UnifiedProviderTone = 'good' | 'attention' | 'bad' | 'neutral';

export type ProviderHeaderCta =
  | { kind: 'reset_custom_path'; label: string; machineName: string }
  | {
      kind: 'repair';
      label: string;
      machineName: string;
      component: 'cli' | 'adapter' | 'all';
      tone: 'bad' | 'attention';
    }
  | {
      kind: 'update_component';
      label: string;
      machineName: string;
      component: 'cli' | 'adapter' | 'all';
    }
  | { kind: 'enable_proxy'; label: string; machineName: string }
  | { kind: 'region_help'; label: string; machineName: string; isLocal: boolean }
  | { kind: 'set_api_key'; label: string; host: UnifiedProviderHost }
  | { kind: 'signin'; label: string; host: UnifiedProviderHost; primary: boolean }
  | { kind: 'install_remote'; label: string; missingMachines: string[] };

export interface UnifiedProviderAggregateOp {
  stepText: string;
  percent: number | null;
  stepIndex: number;
  stepCount: number;
  cancellable: boolean;
  error: boolean;
  errorDetail: string | null;
  recoveryAction: string | null;
  prereqCommand: string | null;
  machineNames: string[];
  opIds: string[];
}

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
  isInstalled: boolean;
  reason: string | null;
  origin: string | null;
  isCustom: boolean;
  isApiKey: boolean;
  hasKey: boolean | null;
  acpVersion: number | null;
  api: OpenAiCompatibleConfigDto | null;
  supportsSignIn: boolean;
  op: ProviderProvisionOpDto | null;
  detection: ProviderDetectionDto | null;
  cliVersion: string | null;
  cliPath: string | null;
  manager: string | null;
  cliInstalledByAssembly: boolean;
  latestCliVersion: string | null;
  latestAdapterVersion: string | null;
  estimatedDownloadMb: number | null;
  pausedSync: boolean;
  brokenKind:
    | 'cli_missing'
    | 'adapter_missing'
    | 'node_missing'
    | 'cli_outdated'
    | 'custom_path_missing'
    | 'region_blocked'
    | 'error'
    | null;
}

export interface UnifiedProviderEntry {
  id: string;
  name: string;
  icon: string | null;
  provisioned: boolean;
  installing: boolean;
  hasDetectedHost: boolean;
  hasExternalAdapter: boolean;
  supportsProxy: boolean;
  estimatedDownloadMb: number | null;
  keptConfigNote: string | null;
  cliBinaryName: string | null;
  homebrewCask: string | null;
  supportsHomebrew: boolean;
  enabled: boolean;
  summaryText: string;
  summaryTone: UnifiedProviderTone;
  models: string[];
  hosts: UnifiedProviderHost[];
  aggregateOp: UnifiedProviderAggregateOp | null;
  headerCta: ProviderHeaderCta | null;
  brokenAction: boolean;
  /** First connected host that needs sign-in (for 1-click inline Sign in CTA). */
  needsSignInHost: UnifiedProviderHost | null;
  /** Preferred connected host for signing in even when status is unverified. */
  defaultSignInHost: UnifiedProviderHost | null;
  /** First connected host needing an API key (for OpenAI-compatible providers). */
  needsApiKeyHost: UnifiedProviderHost | null;
  /** Primary configured host for Edit / Remove actions on custom providers. */
  primaryCustomHost: UnifiedProviderHost | null;
  origin: string | null;
  isCustom: boolean;
  isApiKey: boolean;
  hasKey: boolean | null;
  acpVersion: number | null;
  api: OpenAiCompatibleConfigDto | null;
  supportsSignIn: boolean;
}

export interface UnifiedProvidersInput {
  localEngineMachine: string | null;
  machines: readonly MachineSummary[];
  remoteEngineIds?: Readonly<Record<string, string>>;
  records: readonly ProviderRecord[];
  agentsByMachine: Readonly<Record<string, readonly ProviderCatalogAgent[]>>;
  localInstalledAdapters: Readonly<Record<string, string>>;
  disabledIds: ReadonlySet<string>;
  localMachineLabel?: string;
  catalogRecipes?: readonly ProviderCatalogRecipeDto[];
  policiesByProvider?: Readonly<Record<string, ProviderPolicyDto>>;
  detectionsByKey?: Readonly<Record<string, ProviderDetectionDto>>;
  opsByKey?: Readonly<Record<string, ProviderProvisionOpDto>>;
  catalogLoaded?: boolean;
}

function machineConnected(machine: MachineSummary): boolean {
  return Boolean(
    machine.reachable ||
      machine.connected ||
      machine.local ||
      machine.kind === 'local' ||
      machine.status === 'connected'
  );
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

export function buildUnifiedProviders(input: UnifiedProvidersInput): UnifiedProviderEntry[] {
  const localLabel = input.localMachineLabel?.trim() || getLocalMachineLabel();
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
    catalogLoaded: boolean;
  }

  const localAdapters: Record<string, string> = { ...input.localInstalledAdapters };
  for (const item of localMachine?.updates ?? []) {
    if (item.kind === 'adapter' && item.current) localAdapters[item.name] = item.current;
  }

  const slots: MachineSlot[] = [
    {
      catalogKey: 'local',
      machineName: 'local',
      label: localLabel,
      isLocal: true,
      connected: true,
      engineMachine: input.localEngineMachine,
      adapters: localAdapters,
      catalogLoaded: 'local' in input.agentsByMachine
    },
    ...remoteMachines.map((machine) => {
      const remoteAdapters: Record<string, string> = {};
      for (const item of machine.updates ?? []) {
        if (item.kind === 'adapter' && item.current) remoteAdapters[item.name] = item.current;
      }
      const connected = machineConnected(machine);
      const resolvedEngine = machine.engine || input.remoteEngineIds?.[machine.name] || null;
      return {
        catalogKey: machine.name,
        machineName: machine.name,
        label: machine.name,
        isLocal: false,
        connected,
        // Hard invariant: NEVER fall back to `machine.name`; Engine only knows mirrored `engine`.
        engineMachine: connected && resolvedEngine ? resolvedEngine : null,
        adapters: remoteAdapters,
        catalogLoaded: machine.name in input.agentsByMachine
      };
    })
  ];

  const recipeById = new Map<string, ProviderCatalogRecipeDto>();
  for (const recipe of input.catalogRecipes ?? []) {
    if (recipe?.id) recipeById.set(recipe.id, recipe);
  }

  const providerIds = new Set<string>(recipeById.keys());
  const customOrigins = new Map<string, string>();
  for (const slot of slots) {
    const liveAgents = input.agentsByMachine[slot.catalogKey] ?? [];
    for (const agent of liveAgents) {
      providerIds.add(agent.id);
      if (agent.origin === 'custom' || agent.origin === 'openai' || agent.isApiKey) {
        customOrigins.set(agent.id, agent.origin ?? (agent.isApiKey ? 'openai' : 'custom'));
      }
    }
    if (!slot.catalogLoaded && slot.engineMachine) {
      for (const rec of input.records) {
        if (rec.machine === slot.engineMachine) {
          providerIds.add(rec.id);
        }
      }
    }
  }
  for (const op of Object.values(input.opsByKey ?? {})) {
    if (op?.provider) providerIds.add(op.provider);
  }
  for (const det of Object.values(input.detectionsByKey ?? {})) {
    if (det?.provider) providerIds.add(det.provider);
  }

  const hasCatalogPolicies = Boolean(input.catalogLoaded && input.policiesByProvider);
  const unsorted: { entry: UnifiedProviderEntry; rank: number; order: number }[] = [];

  for (const id of providerIds) {
    const recipe = recipeById.get(id) ?? null;
    const policy = input.policiesByProvider?.[id] ?? null;
    let displayName = recipe?.name?.trim() || '';
    let icon: string | null = recipe?.icon ?? null;
    let entryOrigin: string | null = customOrigins.get(id) ?? null;
    let entryIsApiKey = entryOrigin === 'openai';
    let entryHasKey: boolean | null = null;
    let entryAcpVersion: number | null = null;
    let entryApi: OpenAiCompatibleConfigDto | null = null;
    const modelSet = new Set<string>();
    const isCustomEntry = entryOrigin === 'custom' || entryOrigin === 'openai';

    let hasAnyAgentOrRecord = false;
    let hasAnyActiveOp = false;
    for (const slot of slots) {
      const agent = (input.agentsByMachine[slot.catalogKey] ?? []).find((a) => a.id === id) ?? null;
      const record =
        slot.engineMachine && (!slot.catalogLoaded || agent !== null)
          ? (input.records.find((r) => r.machine === slot.engineMachine && r.id === id) ?? null)
          : null;
      if (agent || record) hasAnyAgentOrRecord = true;
      const op = input.opsByKey?.[`${slot.machineName}::${id}`] ?? null;
      if (hostOpRunning(op)) hasAnyActiveOp = true;
    }

    const provisioned = isCustomEntry
      ? true
      : policy !== null
        ? Boolean(policy.provisioned)
        : hasCatalogPolicies
          ? hasAnyAgentOrRecord || hasAnyActiveOp
          : hasAnyAgentOrRecord || hasAnyActiveOp;

    const hosts: UnifiedProviderHost[] = [];
    for (const slot of slots) {
      const agent = (input.agentsByMachine[slot.catalogKey] ?? []).find((a) => a.id === id) ?? null;
      const record =
        slot.engineMachine && (!slot.catalogLoaded || agent !== null)
          ? (input.records.find((r) => r.machine === slot.engineMachine && r.id === id) ?? null)
          : null;
      const op = input.opsByKey?.[`${slot.machineName}::${id}`] ?? null;
      const detection = input.detectionsByKey?.[`${slot.machineName}::${id}`] ?? null;
      const pausedSync = Boolean(detection?.pausedSync || isHostPausedInPolicy(policy, slot.machineName));

      if (!agent && !record && !op && !detection && isCustomEntry && !slot.isLocal) {
        continue;
      }

      const hostOrigin = agent?.origin ?? (agent?.isApiKey ? 'openai' : null);
      const hostIsApiKey = Boolean(agent?.isApiKey || hostOrigin === 'openai' || agent?.api);
      const hostIsCustom = hostOrigin === 'custom' || hostOrigin === 'openai' || hostIsApiKey;
      const hostHasKey = typeof agent?.hasKey === 'boolean' ? agent.hasKey : null;
      const hostAcpVersion = typeof agent?.acpVersion === 'number' ? agent.acpVersion : null;
      const hostApi = agent?.api ?? null;
      const hostRequiresKey = hostApi?.requiresKey !== false;

      if (!entryOrigin && hostOrigin) entryOrigin = hostOrigin;
      if (hostIsApiKey) entryIsApiKey = true;
      if (entryHasKey === null && hostHasKey !== null) entryHasKey = hostHasKey;
      if (entryAcpVersion === null && hostAcpVersion !== null) entryAcpVersion = hostAcpVersion;
      if (!entryApi && hostApi) entryApi = hostApi;
      if (!displayName) displayName = agent?.name?.trim() || record?.displayName?.trim() || '';
      if (!icon) icon = record?.icon ?? agent?.icon ?? null;
      for (const m of record?.models ?? []) {
        const label = (m.name || m.id).trim();
        if (label) modelSet.add(label);
      }
      for (const m of hostApi?.models ?? []) {
        const label = m.trim();
        if (label) modelSet.add(label);
      }

      const entityId = record?.entityId ?? (agent ? targetIdForAgent(agent) : null);
      const accountContext = record?.accountContext ?? agent?.accountContext ?? '';

      const classified = classifyHost({
        isLocal: slot.isLocal,
        connected: slot.connected,
        engineMachine: slot.engineMachine,
        hasAgent: Boolean(agent),
        record,
        isCustom: hostIsCustom,
        isApiKey: hostIsApiKey,
        hasKey: hostHasKey,
        requiresKey: hostRequiresKey,
        provisioned,
        pausedSync,
        detection,
        op,
        hostLabel: slot.label
      });

      const hostIsInstalled = isHostInstalledState(classified.state);
      const matched = matchAdapterVersion(id, slot.adapters);
      const rawAdapterVersion =
        record?.adapterVersion ?? detection?.adapterVersion ?? matched.version ?? null;
      const rawAdapterName =
        record?.adapter?.trim() || recipe?.adapterName?.trim() || matched.name || null;
      const adapterVersion =
        hostIsInstalled && classified.state !== 'adapter_missing' ? rawAdapterVersion : null;
      const adapterName =
        hostIsInstalled && classified.state !== 'adapter_missing' ? rawAdapterName : null;
      const adapterLabel =
        adapterName && adapterVersion
          ? `${adapterName} ${adapterVersion}`
          : (adapterName ?? adapterVersion);
      const hostSupportsSignIn = hostIsApiKey || !hostIsInstalled
        ? false
        : hostIsCustom
          ? Boolean(
              record &&
                (record.methods.length > 0 ||
                  record.authState === 'needs_sign_in' ||
                  record.authState === 'needsSignIn')
            )
          : true;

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
        isInstalled: hostIsInstalled,
        reason: record?.reason ?? op?.errorDetail ?? detection?.detail ?? null,
        origin: hostOrigin,
        isCustom: hostIsCustom,
        isApiKey: hostIsApiKey,
        hasKey: hostHasKey,
        acpVersion: hostAcpVersion,
        api: hostApi,
        supportsSignIn: hostSupportsSignIn,
        op,
        detection,
        cliVersion: detection?.cliVersion ?? null,
        cliPath: detection?.cliPath ?? null,
        manager: detection?.manager ?? null,
        cliInstalledByAssembly: Boolean(detection?.cliInstalledByAssembly),
        latestCliVersion: detection?.latestVersion ?? null,
        latestAdapterVersion: detection?.latestAdapterVersion ?? null,
        estimatedDownloadMb: detection?.estimatedDownloadMb ?? recipe?.estimatedDownloadMb ?? null,
        pausedSync,
        brokenKind: classified.brokenKind
      });
    }

    const finalName = displayName || fallbackDisplayName(id);
    const enabled = provisioned ? !input.disabledIds.has(id) : false;
    const finalIsCustom = entryOrigin === 'custom' || entryOrigin === 'openai' || entryIsApiKey;
    const aggregateOp = buildAggregateOp(hosts, finalName);
    const installing = Boolean(aggregateOp && !aggregateOp.error);
    const hasDetectedHost = hosts.some(
      (h) =>
        h.state === 'detected' ||
        (!provisioned &&
          !h.isCustom &&
          !h.pausedSync &&
          (h.isLocal || h.connected) &&
          (h.detection?.cliStatus === 'installed' || h.detection?.cliStatus === 'outdated'))
    );
    const supportsSignIn = !entryIsApiKey && hosts.some((h) => h.supportsSignIn);
    const needsSignInHost = supportsSignIn
      ? (hosts.find(
          (h) => h.supportsSignIn && h.state === 'needs_sign_in' && Boolean(h.engineMachine && h.entityId)
        ) ?? null)
      : null;
    const defaultSignInHost = supportsSignIn
      ? (needsSignInHost ??
        hosts.find((h) => h.supportsSignIn && h.isLocal && Boolean(h.engineMachine && h.entityId)) ??
        hosts.find((h) => h.supportsSignIn && Boolean(h.engineMachine && h.entityId)) ??
        null)
      : null;
    const needsApiKeyHost = entryIsApiKey
      ? (hosts.find((h) => h.state === 'needs_sign_in' && Boolean(h.engineMachine)) ?? null)
      : null;
    const primaryCustomHost = finalIsCustom
      ? (hosts.find((h) => h.isLocal && Boolean(h.engineMachine)) ??
        hosts.find((h) => Boolean(h.engineMachine)) ??
        null)
      : null;

    const { summaryText, summaryTone, headerCta, brokenAction } = buildHeaderCtaAndSummary({
      id,
      name: finalName,
      provisioned,
      enabled,
      hosts,
      isApiKey: entryIsApiKey,
      isCustom: finalIsCustom,
      supportsSignIn,
      needsApiKeyHost,
      needsSignInHost,
      defaultSignInHost,
      aggregateOp,
      recipe,
      localLabel
    });

    const sortRank = provisioned || installing ? 0 : hasDetectedHost ? 1 : 2;

    unsorted.push({
      rank: sortRank,
      order: recipe?.sortOrder ?? (finalIsCustom ? 500 : 900),
      entry: {
        id,
        name: finalName,
        icon,
        provisioned,
        installing,
        hasDetectedHost,
        hasExternalAdapter: recipe?.hasExternalAdapter ?? recipe?.adapterKind !== 'builtin_cli',
        supportsProxy: Boolean(recipe?.supportsProxy),
        estimatedDownloadMb: recipe?.estimatedDownloadMb ?? null,
        keptConfigNote: recipe?.keptConfigNote ?? null,
        cliBinaryName: recipe?.cliBinaryName ?? null,
        homebrewCask: recipe?.homebrewCask ?? null,
        supportsHomebrew: recipe?.supportsHomebrew ?? true,
        enabled,
        summaryText,
        summaryTone,
        models: [...modelSet],
        hosts,
        aggregateOp,
        headerCta,
        brokenAction,
        needsSignInHost,
        defaultSignInHost,
        needsApiKeyHost,
        primaryCustomHost,
        origin: entryOrigin,
        isCustom: finalIsCustom,
        isApiKey: entryIsApiKey,
        hasKey: entryHasKey,
        acpVersion: entryAcpVersion,
        api: entryApi,
        supportsSignIn
      }
    });
  }

  unsorted.sort(
    (a, b) =>
      a.rank - b.rank ||
      a.order - b.order ||
      a.entry.name.localeCompare(b.entry.name)
  );
  return unsorted.map((item) => item.entry);
}

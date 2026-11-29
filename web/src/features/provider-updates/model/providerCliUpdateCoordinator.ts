/**
 * providerCliUpdateCoordinator.ts — pure ACP provider CLI version checking and
 * `updates/checkCli` target validation extracted cleanly so unit tests run
 * directly under `node --test` without Svelte runes compilation.
 */

export type CliStatus = {
  provider: string;
  label: string;
  version: string | null;
  availableVersion: string | null;
  comparison: string | null;
  error: string | null;
};

export type CliUpdateState = {
  checking: boolean;
  updating: string | null;
  statuses: CliStatus[];
  message: string;
};

export interface CliUpdateItemLike {
  kind: string;
  name: string;
  current?: string | null;
  wanted?: string | null;
  state: string;
}

export interface CliMachineLike {
  engine?: string | null;
  updates?: CliUpdateItemLike[];
}

export interface CliInstalledSnapshot {
  clis?: { family: string; version?: string | null }[];
}

export interface CliAgentLike {
  id: string;
  name?: string | null;
  targetId?: string | null;
  accountContext?: string | null;
  providerTargetId?: string | null;
}

export interface CliCheckCallArgs {
  machineId: string;
  providerId: string;
  accountContext: string;
  configurationTargetId: string;
}

export interface CliCheckResultLike {
  installedVersion?: string | null;
  candidate?: { version: string } | null;
  comparison?: string | null;
  reason?: string | null;
}

export interface ProviderCliUpdateTransport {
  findMachine: (machineName?: string) => CliMachineLike | null;
  localEngineMachine: () => string | null;
  resolveRemoteEngineMachine?: (
    machineName: string,
    options: { signal?: AbortSignal }
  ) => Promise<string | null>;
  refreshAgentsForCatalog?: (machineName?: string) => Promise<readonly CliAgentLike[]>;
  agentsForCatalog: (catalogKey: string) => readonly CliAgentLike[];
  resolveLabel: (providerId: string) => string;
  fetchInstalledTools: (options: { signal?: AbortSignal }) => Promise<CliInstalledSnapshot>;
  checkProviderCli: (
    args: CliCheckCallArgs,
    options: { signal?: AbortSignal }
  ) => Promise<CliCheckResultLike>;
  formatError: (error: unknown) => string;
}

const CONFIGURATION_TARGET_ID_RE = /^[0-9a-f]{64}$/;

/**
 * Unwraps an agent `targetId` for `updates/checkCli` and `updates/updateCli`.
 * Local agents supply a bare 64-char hex id; `RemoteMachine.AgentsAsync` prefixes
 * remote targets with `<64-hex-connection-hash>:` (and `<machineId>:` is also accepted
 * for remote targets). Rejects mismatched or malformed prefixes.
 */
export function unwrapConfigurationTargetId(
  targetId: string | null | undefined,
  options: { isRemote?: boolean; machineId?: string | null } = {}
): string | null {
  if (typeof targetId !== 'string') return null;
  if (CONFIGURATION_TARGET_ID_RE.test(targetId)) return targetId;
  if (!options.isRemote) return null;
  const colon = targetId.indexOf(':');
  if (colon <= 0 || colon !== targetId.lastIndexOf(':')) return null;
  const prefix = targetId.slice(0, colon);
  const suffix = targetId.slice(colon + 1);
  if (!CONFIGURATION_TARGET_ID_RE.test(suffix)) return null;
  if (CONFIGURATION_TARGET_ID_RE.test(prefix)) return suffix;
  if (options.machineId && prefix === options.machineId) return suffix;
  return null;
}

export async function runProviderCliCheck(
  state: CliUpdateState,
  owner: AbortSignal,
  transport: ProviderCliUpdateTransport,
  machineName?: string
): Promise<void> {
  if (owner.aborted || state.checking || state.updating) return;
  state.checking = true;
  state.message = '';
  try {
    const byProvider = new Map<string, CliStatus>();
    const machine = transport.findMachine(machineName);

    for (const item of machine?.updates ?? []) {
      if (item.kind !== 'cli') continue;
      byProvider.set(item.name, {
        provider: item.name,
        label: transport.resolveLabel(item.name),
        version: item.current ?? null,
        availableVersion: item.wanted ?? null,
        comparison: item.state,
        error: null
      });
    }

    if (!machineName) {
      const installed = await transport.fetchInstalledTools({ signal: owner });
      if (owner.aborted) return;
      for (const cli of installed.clis ?? []) {
        const existing = byProvider.get(cli.family);
        byProvider.set(cli.family, {
          provider: cli.family,
          label: transport.resolveLabel(cli.family),
          version: cli.version ?? existing?.version ?? null,
          availableVersion: existing?.availableVersion ?? null,
          comparison: existing?.comparison ?? null,
          error: existing?.error ?? null
        });
      }
    }

    // Enrich with `updates/checkCli` when `.NET` `machines/agents` supplies a
    // 64-character hex `targetId` and a non-null `accountContext` ("" is valid for default sign-ins).
    let machineId = machine?.engine ?? (!machineName ? transport.localEngineMachine() : null);
    if (!machineId && machineName && transport.resolveRemoteEngineMachine) {
      try {
        machineId = await transport.resolveRemoteEngineMachine(machineName, { signal: owner });
      } catch {
        machineId = null;
      }
      if (owner.aborted) return;
    }
    const catalogKey = machineName || 'local';
    let agents = transport.agentsForCatalog(catalogKey);
    if (agents.length === 0 && transport.refreshAgentsForCatalog) {
      agents = await transport.refreshAgentsForCatalog(machineName);
      if (owner.aborted) return;
    }
    if (machineId && agents.length > 0) {
      for (const agent of agents) {
        if (owner.aborted) return;
        const targetId = unwrapConfigurationTargetId(agent.targetId, {
          isRemote: Boolean(machineName),
          machineId
        });
        const accountContext = agent.accountContext;
        if (!targetId) continue;
        if (typeof accountContext !== 'string') continue;
        try {
          const check = await transport.checkProviderCli(
            {
              machineId,
              providerId: agent.id,
              accountContext,
              configurationTargetId: targetId
            },
            { signal: owner }
          );
          if (owner.aborted) return;
          byProvider.set(agent.id, {
            provider: agent.id,
            label: agent.name?.trim() || transport.resolveLabel(agent.id),
            version: check.installedVersion ?? null,
            availableVersion: check.candidate?.version ?? null,
            comparison: check.comparison ?? null,
            error: check.reason && check.comparison === 'unverified' ? check.reason : null
          });
        } catch {
          // Adapters without an independent CLI (unsupported_provider) are skipped cleanly.
        }
      }
    }

    if (!owner.aborted) {
      state.statuses = [...byProvider.values()].sort((a, b) => a.provider.localeCompare(b.provider));
    }
  } catch (error) {
    if (!owner.aborted) {
      state.message = transport.formatError(error);
    }
  } finally {
    state.checking = false;
  }
}

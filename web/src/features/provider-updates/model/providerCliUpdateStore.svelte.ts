/**
 * providerCliUpdateStore.svelte.ts — generic ACP provider CLI version reading and
 * update coordination backed by `.NET` `updates/installed`, `updates/checkCli`,
 * and `machines` topic (zero hardcoded provider-name branches).
 */

import { machineDirectoryStore, type MachineSummary } from '@/entities/machine';
import { providerDirectoryStore } from '@/entities/provider';
import {
  checkProviderCli,
  fetchInstalledTools,
  runProviderCliUpdate,
  socketConnectionStore
} from '@/shared/api';
import { presentError } from '@/shared/lib';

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

function findMachine(machineName?: string): MachineSummary | null {
  if (machineName) {
    return machineDirectoryStore.getByName(machineName);
  }
  return (
    machineDirectoryStore.getByName('local') ??
    machineDirectoryStore.list.find((m) => m.local || m.kind === 'local' || !m.name) ??
    null
  );
}

export async function checkProviderClis(
  state: CliUpdateState,
  owner: AbortSignal,
  machineName?: string
): Promise<void> {
  if (owner.aborted || state.checking || state.updating) return;
  state.checking = true;
  state.message = '';
  try {
    const byProvider = new Map<string, CliStatus>();
    const machine = findMachine(machineName);

    for (const item of machine?.updates ?? []) {
      if (item.kind !== 'cli') continue;
      byProvider.set(item.name, {
        provider: item.name,
        label: providerDirectoryStore.displayNameFor(item.name),
        version: item.current ?? null,
        availableVersion: item.wanted ?? null,
        comparison: item.state,
        error: null
      });
    }

    if (!machineName) {
      const installed = await fetchInstalledTools({ signal: owner });
      if (owner.aborted) return;
      for (const cli of installed.clis ?? []) {
        const existing = byProvider.get(cli.family);
        byProvider.set(cli.family, {
          provider: cli.family,
          label: providerDirectoryStore.displayNameFor(cli.family),
          version: cli.version ?? existing?.version ?? null,
          availableVersion: existing?.availableVersion ?? null,
          comparison: existing?.comparison ?? null,
          error: existing?.error ?? null
        });
      }
    }

    // Enrich with `updates/checkCli` when full provider target metadata is available.
    const machineId = machine?.engine ?? (!machineName ? socketConnectionStore.localEngineMachine : null);
    const catalogKey = machineName || 'local';
    const agents = providerDirectoryStore.agentsByMachine[catalogKey] ?? [];
    if (machineId && agents.length > 0) {
      for (const agent of agents) {
        if (owner.aborted) return;
        const targetId = agent.providerTargetId ?? agent.targetId;
        const accountContext = agent.accountContext;
        if (!targetId || targetId.length !== 64 || !accountContext) continue;
        try {
          const check = await checkProviderCli(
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
            label: agent.name?.trim() || providerDirectoryStore.displayNameFor(agent.id),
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
      state.message = presentError(error).summary;
    }
  } finally {
    state.checking = false;
  }
}

export async function updateProviderCli(
  provider: string,
  state: CliUpdateState,
  owner: AbortSignal,
  machineName?: string
): Promise<void> {
  if (owner.aborted || state.checking || state.updating) return;
  state.updating = provider;
  state.message = '';
  try {
    await runProviderCliUpdate(provider, machineName);
  } catch (error) {
    if (!owner.aborted) {
      const label = providerDirectoryStore.displayNameFor(provider);
      state.message = `${label}: ${presentError(error).summary}`;
    }
  } finally {
    state.updating = null;
  }
}

/**
 * providerCliUpdateStore.svelte.ts — generic ACP provider CLI version reading and
 * update coordination backed by `.NET` `updates/installed`, `updates/checkCli`,
 * `updates/updateCli`, and `machines` topic (zero hardcoded provider-name branches).
 */

import { machineDirectoryStore, type MachineSummary } from '@/entities/machine';
import { providerDirectoryStore } from '@/entities/provider';
import {
  checkProviderCli,
  fetchInstalledTools,
  resolveSessionSource,
  runProviderCliUpdate,
  socketConnectionStore
} from '@/shared/api';
import { presentError } from '@/shared/lib';
import {
  runProviderCliCheck,
  type CliStatus,
  type CliUpdateState,
  type ProviderCliUpdateTransport
} from './providerCliUpdateCoordinator';

export type { CliStatus, CliUpdateState };

const CONFIGURATION_TARGET_ID_RE = /^[0-9a-f]{64}$/;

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

async function resolveRemoteEngineMachine(
  machineName: string,
  options: { signal?: AbortSignal }
): Promise<string | null> {
  const resolved = await resolveSessionSource(machineName, options);
  return resolved.machine || null;
}

const defaultTransport: ProviderCliUpdateTransport = {
  findMachine,
  localEngineMachine: () => socketConnectionStore.localEngineMachine,
  resolveRemoteEngineMachine,
  refreshAgentsForCatalog: (machineName) => providerDirectoryStore.refreshAgents(machineName ?? ''),
  agentsForCatalog: (catalogKey) => providerDirectoryStore.agentsByMachine[catalogKey] ?? [],
  resolveLabel: (providerId) => providerDirectoryStore.displayNameFor(providerId),
  fetchInstalledTools,
  checkProviderCli,
  formatError: (error) => presentError(error).summary
};

export async function checkProviderClis(
  state: CliUpdateState,
  owner: AbortSignal,
  machineName?: string
): Promise<void> {
  await runProviderCliCheck(state, owner, defaultTransport, machineName);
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
  const label = providerDirectoryStore.displayNameFor(provider);
  try {
    const machine = findMachine(machineName);
    let machineId = machine?.engine ?? (!machineName ? socketConnectionStore.localEngineMachine : null);
    if (!machineId && machineName) {
      machineId = await resolveRemoteEngineMachine(machineName, { signal: owner });
      if (owner.aborted) return;
    }
    const catalogKey = machineName || 'local';
    let agents = providerDirectoryStore.agentsByMachine[catalogKey] ?? [];
    if (agents.length === 0) {
      agents = await providerDirectoryStore.refreshAgents(machineName ?? '');
      if (owner.aborted) return;
    }
    const agent = agents.find((entry) => entry.id === provider);
    const targetId = agent?.targetId;
    const accountContext = agent?.accountContext;
    if (
      !machineId ||
      !agent ||
      typeof targetId !== 'string' ||
      !CONFIGURATION_TARGET_ID_RE.test(targetId) ||
      typeof accountContext !== 'string'
    ) {
      state.message = `${label}: CLI target configuration is not available yet. Click Read CLI versions first.`;
      return;
    }
    const result = await runProviderCliUpdate(
      {
        machineId,
        providerId: agent.id,
        accountContext,
        configurationTargetId: targetId
      },
      { signal: owner }
    );
    if (owner.aborted) return;
    state.message = `${label}: ${result.message}`;
    if (result.installedVersion) {
      state.statuses = state.statuses.map((entry) =>
        entry.provider === provider
          ? {
              ...entry,
              version: result.installedVersion ?? entry.version,
              comparison: result.updated ? 'up_to_date' : entry.comparison,
              error: null
            }
          : entry
      );
    }
  } catch (error) {
    if (!owner.aborted) {
      state.message = `${label}: ${presentError(error).summary}`;
    }
  } finally {
    state.updating = null;
  }
}

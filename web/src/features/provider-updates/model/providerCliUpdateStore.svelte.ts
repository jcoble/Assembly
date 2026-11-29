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
import {
  runProviderCliCheck,
  type CliStatus,
  type CliUpdateState,
  type ProviderCliUpdateTransport
} from './providerCliUpdateCoordinator';

export type { CliStatus, CliUpdateState };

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

const defaultTransport: ProviderCliUpdateTransport = {
  findMachine,
  localEngineMachine: () => socketConnectionStore.localEngineMachine,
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

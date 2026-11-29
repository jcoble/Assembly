/**
 * providerUpdateStore.svelte.ts — reactive Svelte 5 store for ACP provider adapter
 * updates backed by `.NET` `updates/*` RPCs and the `machines` topic.
 */

import { machineDirectoryStore, type MachineSummary } from '@/entities/machine';
import { providerDirectoryStore } from '@/entities/provider';
import {
  cancelMachineUpdates,
  checkMachineUpdates,
  fetchInstalledTools,
  restartUpdatedProviders,
  startMachineUpdates
} from '@/shared/api';
import {
  buildProviderUpdateStatus,
  createInitialProviderUpdateState,
  providerVersionSummary,
  runProviderUpdateCheck,
  runProviderUpdateInstall,
  type ProviderUpdateOperations,
  type ProviderUpdateState
} from './providerUpdateCoordinator';

export * from './providerUpdateCoordinator';

export const providerUpdateState = $state<ProviderUpdateState>(createInitialProviderUpdateState());

export function createProviderUpdateState(): ProviderUpdateState {
  const state = $state<ProviderUpdateState>(createInitialProviderUpdateState());
  return state;
}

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

const resolveLabel = (id: string): string => providerDirectoryStore.displayNameFor(id);

const defaultOperations: ProviderUpdateOperations = {
  resolveLabel,
  async check(signal: AbortSignal, machineName?: string) {
    if (machineName) {
      await checkMachineUpdates(machineName, { signal });
      return buildProviderUpdateStatus(findMachine(machineName), null, machineName, resolveLabel);
    }
    const installed = await fetchInstalledTools({ signal });
    return buildProviderUpdateStatus(findMachine(), installed, 'This machine', resolveLabel);
  },
  async install(_provider: string, signal: AbortSignal, machineName?: string) {
    await startMachineUpdates({ signal });
    const installed = machineName ? null : await fetchInstalledTools({ signal });
    return buildProviderUpdateStatus(
      findMachine(machineName),
      installed,
      machineName ?? 'This machine',
      resolveLabel
    );
  },
  async restart(_machineName?: string) {
    await restartUpdatedProviders();
  }
};

/** Reconciles live `machines` topic progress/updates onto a `ProviderUpdateState`. */
export function syncProviderUpdateStatusFromMachine(
  state: ProviderUpdateState,
  machineName?: string
): void {
  const machine = findMachine(machineName);
  if (!machine) return;
  const hasAdapters = (machine.updates ?? []).some((item) => item.kind === 'adapter');
  if (!hasAdapters && !machine.updating && !machine.restartReady && !machine.updateNote) return;

  const prevAdapters: Record<string, string> = {};
  for (const entry of state.status?.providers ?? []) {
    if (entry.currentVersion) prevAdapters[entry.provider] = entry.currentVersion;
  }
  const status = buildProviderUpdateStatus(
    machine,
    Object.keys(prevAdapters).length > 0 ? { adapters: prevAdapters } : null,
    machineName ?? 'This machine',
    resolveLabel
  );
  state.status = status;

  if (machine.updating) {
    state.phase = 'installing';
    state.message =
      machine.updateNote ??
      (machine.updatePercent != null
        ? `Updating provider adapters… ${machine.updatePercent}%`
        : 'Updating provider adapters…');
  } else if (machine.restarting) {
    state.phase = 'installing';
    state.message = machine.restartNote ?? 'Restarting Assembly…';
  } else if (machine.restartReady) {
    state.phase = 'restart';
    state.message =
      machine.restartNote ??
      `Assembly ${machine.restartReady} is ready. Restart to apply updates.`;
  } else if (machine.updateNote) {
    state.message = machine.updateNote;
    if (state.phase === 'installing') {
      state.phase = status.updateAvailable ? 'available' : 'current';
    }
  } else if (state.phase === 'installing') {
    state.phase = status.updateAvailable ? 'available' : 'current';
    state.message = status.updateAvailable
      ? providerVersionSummary(status, resolveLabel)
      : 'Provider adapters are up to date.';
  }
}

export async function checkForProviderUpdates(
  stopSignal: AbortSignal,
  state: ProviderUpdateState = providerUpdateState,
  machineName?: string
): Promise<void> {
  await runProviderUpdateCheck(state, stopSignal, defaultOperations, machineName);
}

export async function installProviderUpdates(
  provider: string,
  stopSignal: AbortSignal,
  state: ProviderUpdateState = providerUpdateState,
  machineName?: string
): Promise<void> {
  await runProviderUpdateInstall(provider, state, stopSignal, defaultOperations, machineName);
}

export async function cancelProviderUpdates(
  stopSignal: AbortSignal,
  state: ProviderUpdateState = providerUpdateState
): Promise<void> {
  if (stopSignal.aborted) return;
  try {
    await cancelMachineUpdates({ signal: stopSignal });
    if (!stopSignal.aborted) {
      state.message = 'Update cancelled.';
      state.phase = state.status?.updateAvailable ? 'available' : 'idle';
    }
  } catch (error) {
    if (!stopSignal.aborted) {
      state.message = error instanceof Error ? error.message : String(error);
    }
  }
}

export async function restartProviders(
  state: ProviderUpdateState,
  machineName?: string
): Promise<void> {
  if (state.phase === 'installing') return;
  state.phase = 'installing';
  state.message = `Restarting ${machineName ? 'the remote server' : 'Assembly'}…`;
  try {
    await restartUpdatedProviders();
    if (machineName) {
      state.phase = 'reconnecting';
      state.status = null;
      state.message = 'Remote server restarting. Reconnecting…';
    }
  } catch (error) {
    state.phase = 'restart';
    state.message = error instanceof Error ? error.message : String(error);
  }
}

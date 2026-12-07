/**
 * Pure cancel-cleanup logic for `AddMachineModal`.
 * Cancels any in-flight SSH install operation and removes any unverified/incomplete
 * newly saved machine row so cancelled machines never linger as broken ghosts.
 * Zero Svelte runes and zero `@/` runtime imports so Node unit tests exercise directly.
 */

export interface AddMachineCancelState {
  editingName: string | null;
  installingNow: boolean;
  savedMachineName: string | null;
  inFlightNewMachineName: string | null;
}

export interface AddMachineCancelPlan {
  cancelInstallMachine: string | null;
  removeUnverifiedMachine: string | null;
}

export interface AddMachineCancelTransport {
  cancelMachineUpdates: (options: { machine?: string; signal?: AbortSignal }) => Promise<unknown>;
  removeMachine: (name: string, options?: { signal?: AbortSignal }) => Promise<unknown>;
}

export function resolveAddMachineCancelCleanup(
  state: AddMachineCancelState
): AddMachineCancelPlan {
  const cancelInstallMachine = state.installingNow
    ? (state.savedMachineName ?? state.editingName ?? null)
    : null;
  const removeUnverifiedMachine = !state.editingName
    ? (state.savedMachineName ?? state.inFlightNewMachineName ?? null)
    : null;
  return {
    cancelInstallMachine,
    removeUnverifiedMachine
  };
}

export async function cleanupCancelledAddMachine(
  plan: AddMachineCancelPlan,
  transport: AddMachineCancelTransport
): Promise<void> {
  if (plan.cancelInstallMachine) {
    try {
      await transport.cancelMachineUpdates({ machine: plan.cancelInstallMachine });
    } catch {
      // Best-effort cancellation of remote SSH install.
    }
  }
  if (plan.removeUnverifiedMachine) {
    try {
      await transport.removeMachine(plan.removeUnverifiedMachine);
    } catch {
      // Best-effort removal of unverified incomplete machine row.
    }
  }
}

export interface SaveMachineArgs {
  name: string;
  ssh: string;
  port?: number;
  tokenFile?: string;
}

export interface ConnectMachineProbeResult {
  name: string;
  connected?: boolean;
  reachable?: boolean;
  local?: boolean;
  kind?: string | null;
  status?: string | null;
  reason?: string | null;
  reasonCode?: string | null;
}

export interface AddMachineSaveTransport {
  saveMachine: (args: SaveMachineArgs, options?: { signal?: AbortSignal }) => Promise<unknown>;
  connectMachine: (name: string, options?: { signal?: AbortSignal }) => Promise<ConnectMachineProbeResult>;
  removeMachine: (name: string, options?: { signal?: AbortSignal }) => Promise<unknown>;
  isMachineConnected: (res: ConnectMachineProbeResult) => boolean;
  presentErrorSummary: (error: unknown) => string;
  isAbort: (error: unknown) => boolean;
}

export type SaveAndConnectOutcome =
  | { status: 'aborted' }
  | { status: 'connected' }
  | {
      status: 'host_not_installed';
      machineName: string;
      ssh: string;
      detail: string;
    }
  | {
      status: 'failed';
      savedMachineName: string | null;
      errorMessage: string;
    };

export async function executeSaveAndConnectMachine(
  options: {
    args: SaveMachineArgs;
    connectAfter: boolean;
    wasNew: boolean;
    existingSavedMachineName: string | null;
    signal?: AbortSignal;
    onConnecting?: (machineName: string) => void;
  },
  transport: AddMachineSaveTransport
): Promise<SaveAndConnectOutcome> {
  const { args, connectAfter, wasNew, existingSavedMachineName, signal, onConnecting } = options;
  const savedName = args.name;
  let savedNewRow = false;

  try {
    await transport.saveMachine(args, { signal });
    if (signal?.aborted) return { status: 'aborted' };
    if (wasNew) savedNewRow = true;

    if (!connectAfter) return { status: 'connected' };

    onConnecting?.(savedName);
    const res = await transport.connectMachine(savedName, { signal });
    if (signal?.aborted) return { status: 'aborted' };

    if (transport.isMachineConnected(res)) {
      return { status: 'connected' };
    }

    if (res.reasonCode === 'host_not_installed') {
      return {
        status: 'host_not_installed',
        machineName: savedName,
        ssh: args.ssh,
        detail:
          res.reason ||
          `SSH connected to ${args.ssh}, but Assembly host isn't installed there yet.`
      };
    }

    if (wasNew) {
      let rolledBack = false;
      try {
        await transport.removeMachine(savedName, { signal });
        rolledBack = true;
      } catch {
        // Best-effort rollback of brand-new unreachable entry; bind to savedName if remove failed.
      }
      if (signal?.aborted) return { status: 'aborted' };
      return {
        status: 'failed',
        savedMachineName: rolledBack ? existingSavedMachineName : savedName,
        errorMessage: rolledBack
          ? `Couldn't connect to ${args.ssh}: ${res.reason || 'SSH unreachable'}. Nothing was saved — check the host or use Save only.`
          : `Saved as ${savedName}, but couldn't connect yet: ${res.reason || 'SSH unreachable'}`
      };
    }

    return {
      status: 'failed',
      savedMachineName: existingSavedMachineName,
      errorMessage: `Saved ${savedName}, but couldn't connect yet: ${res.reason || 'Offline'}`
    };
  } catch (error) {
    if (signal?.aborted || transport.isAbort(error)) {
      return { status: 'aborted' };
    }
    let nextSavedMachineName = existingSavedMachineName;
    if (savedNewRow) {
      try {
        await transport.removeMachine(savedName);
      } catch {
        nextSavedMachineName = savedName;
      }
    }
    return {
      status: 'failed',
      savedMachineName: nextSavedMachineName,
      errorMessage: transport.presentErrorSummary(error)
    };
  }
}

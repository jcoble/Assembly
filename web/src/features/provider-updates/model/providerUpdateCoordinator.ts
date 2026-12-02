/**
 * providerUpdateCoordinator.ts — pure types, generic ACP adapter update projection,
 * clock-driven restart countdown, reconnect state machine, and concurrency-safe
 * check/install runner for `features/provider-updates/`.
 *
 * Zero hardcoded provider-name branches: display names come from the backend or
 * generic title-casing of the adapter id.
 */

export type ProviderUpdateVersion = {
  provider: string;
  displayName?: string;
  currentVersion: string | null;
  availableVersion: string | null;
  updateAvailable: boolean;
  state?: string;
};

export type ProviderUpdateStatus = {
  target: string;
  updateAvailable: boolean;
  restartRequired: boolean;
  cancellable: boolean;
  updating: boolean;
  updatePercent: number | null;
  providers: ProviderUpdateVersion[];
};

export type ProviderUpdatePhase =
  | 'idle'
  | 'checking'
  | 'available'
  | 'current'
  | 'installing'
  | 'restart'
  | 'reconnecting'
  | 'error';

export type ProviderUpdateState = {
  phase: ProviderUpdatePhase;
  generation: number;
  installingProvider: string | null;
  message: string;
  status: ProviderUpdateStatus | null;
};

export interface MachineUpdateItemLike {
  kind: string;
  name: string;
  current?: string | null;
  wanted?: string | null;
  state: string;
}

export interface MachineUpdateSource {
  name?: string | null;
  local?: boolean;
  updates?: MachineUpdateItemLike[];
  updating?: boolean;
  updateNote?: string | null;
  updatePercent?: number | null;
  updateCancellable?: boolean;
  restartReady?: string | null;
  restarting?: boolean;
  restartNote?: string | null;
}

export interface InstalledToolsSnapshot {
  adapters: Record<string, string>;
  packaging?: string | null;
}

export function createInitialProviderUpdateState(): ProviderUpdateState {
  return {
    phase: 'idle',
    generation: 0,
    installingProvider: null,
    message: '',
    status: null
  };
}

export function formatAdapterLabel(adapterId: string, resolveLabel?: (id: string) => string): string {
  const resolved = resolveLabel?.(adapterId)?.trim();
  if (resolved) return resolved;
  return adapterId
    .trim()
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map((part) => `${part[0]?.toUpperCase() ?? ''}${part.slice(1)}`)
    .join(' ');
}

/**
 * Builds `ProviderUpdateStatus` dynamically from `.NET` `machines` topic updates
 * (`kind === 'adapter'`) merged with `updates/installed` adapter versions.
 */
export function buildProviderUpdateStatus(
  machine: MachineUpdateSource | null,
  installed?: InstalledToolsSnapshot | null,
  targetLabel = 'This machine',
  resolveLabel?: (id: string) => string
): ProviderUpdateStatus {
  const byId = new Map<string, ProviderUpdateVersion>();

  for (const item of machine?.updates ?? []) {
    if (item.kind !== 'adapter') continue;
    const id = item.name;
    byId.set(id, {
      provider: id,
      displayName: formatAdapterLabel(id, resolveLabel),
      currentVersion: item.current ?? null,
      availableVersion: item.wanted ?? item.current ?? null,
      updateAvailable: item.state === 'behind',
      state: item.state
    });
  }

  if (installed?.adapters) {
    for (const [id, version] of Object.entries(installed.adapters)) {
      const existing = byId.get(id);
      if (existing) {
        if (!existing.currentVersion && version) {
          byId.set(id, { ...existing, currentVersion: version });
        }
      } else {
        byId.set(id, {
          provider: id,
          displayName: formatAdapterLabel(id, resolveLabel),
          currentVersion: version,
          availableVersion: version,
          updateAvailable: false,
          state: 'current'
        });
      }
    }
  }

  const providers = [...byId.values()].sort((a, b) => a.provider.localeCompare(b.provider));
  const updateAvailable = providers.some((entry) => entry.updateAvailable);

  return {
    target: targetLabel,
    updateAvailable,
    restartRequired: Boolean(machine?.restartReady),
    cancellable: Boolean(machine?.updateCancellable),
    updating: Boolean(machine?.updating),
    updatePercent: machine?.updatePercent ?? null,
    providers
  };
}

/** Formats one adapter version row: an arrow only for a real update, never a downgrade. */
export function providerVersionLine(
  provider: ProviderUpdateVersion,
  resolveLabel?: (id: string) => string
): string {
  const name = provider.displayName?.trim() || formatAdapterLabel(provider.provider, resolveLabel);
  const current = provider.currentVersion;
  const available = provider.availableVersion;
  if (provider.updateAvailable && available) {
    if (current && current === available) {
      return `${name}: ${current} (bundle refresh available)`;
    }
    return `${name}: ${current ?? 'Not installed'} → ${available}`;
  }
  if (!current) {
    return available ? `${name}: Not installed → ${available}` : `${name}: Not installed`;
  }
  if (!available || current === available) return `${name}: ${current}`;
  if (provider.state === 'unknown') return `${name}: ${current}`;
  return `${name}: ${current} installed · Assembly release ${available}`;
}

export function providerVersionSummary(
  status: ProviderUpdateStatus,
  resolveLabel?: (id: string) => string
): string {
  return status.providers
    .filter((provider) => provider.updateAvailable)
    .map((provider) => {
      const label = provider.displayName?.trim() || formatAdapterLabel(provider.provider, resolveLabel);
      return provider.availableVersion ? `${label} ${provider.availableVersion}` : label;
    })
    .join(' · ');
}

export type RestartCountdown = {
  phase: 'counting' | 'cancelled' | 'finished';
  endsAtMs: number;
  remaining: number;
};

export function startRestartCountdown(nowMs: number, seconds = 10): RestartCountdown {
  return {
    phase: 'counting',
    endsAtMs: nowMs + seconds * 1000,
    remaining: seconds
  };
}

/** Clock-driven countdown step (uses `backendClockStore.nowMs`, zero `setInterval`). */
export function stepRestartCountdown(
  countdown: RestartCountdown,
  event: 'tick' | 'cancel' | 'restart-now',
  nowMs: number
): RestartCountdown {
  if (countdown.phase !== 'counting') return countdown;
  if (event === 'cancel') return { ...countdown, phase: 'cancelled' };
  if (event === 'restart-now') return { ...countdown, phase: 'finished', remaining: 0 };
  const remaining = Math.max(0, Math.ceil((countdown.endsAtMs - nowMs) / 1000));
  return remaining > 0
    ? { ...countdown, phase: 'counting', remaining }
    : { ...countdown, phase: 'finished', remaining: 0 };
}

const BUSY_STATES = new Set([
  'starting',
  'working',
  'waiting-approval',
  'waiting-input',
  'interrupting',
  'running'
]);

export interface BusySessionCandidate {
  title?: string | null;
  id: string;
  machine?: string | null;
  status?: string | null;
}

/** Titles of sessions on `machineName` that a remote server restart would interrupt. */
export function sessionsEndedByRestart(
  sessions: readonly BusySessionCandidate[],
  machineName: string
): string[] {
  return sessions
    .filter(
      (session) =>
        session.machine === machineName && BUSY_STATES.has((session.status ?? '').toLowerCase())
    )
    .map((session) => session.title?.trim() || session.id);
}

export type RestartReconnect = 'waiting-for-drop' | 'waiting-for-connect' | 'recheck';

/** After a remote restart, wait for connection drop then reconnection before re-checking. */
export function restartReconnectStep(
  step: RestartReconnect,
  connected: boolean
): RestartReconnect {
  if (step === 'waiting-for-drop') return connected ? step : 'waiting-for-connect';
  if (step === 'waiting-for-connect' && connected) return 'recheck';
  return step;
}

export interface ProviderUpdateOperations {
  check: (signal: AbortSignal, machineName?: string) => Promise<ProviderUpdateStatus>;
  install: (
    provider: string,
    signal: AbortSignal,
    machineName?: string
  ) => Promise<ProviderUpdateStatus>;
  restart: (machineName?: string) => Promise<void>;
  resolveLabel?: (id: string) => string;
}

export interface ProviderUpdateTransport {
  findMachine: (machineName?: string) => MachineUpdateSource | null;
  resolveLabel: (id: string) => string;
  fetchInstalledTools: (options: { signal?: AbortSignal }) => Promise<InstalledToolsSnapshot>;
  checkMachineUpdates: (machine: string, options: { signal?: AbortSignal }) => Promise<unknown>;
  startMachineUpdates: (options: { signal?: AbortSignal }) => Promise<unknown>;
  installMachineUpdate: (machine: string, options: { signal?: AbortSignal }) => Promise<unknown>;
  restartUpdatedProviders: (options?: { machine?: string; signal?: AbortSignal }) => Promise<unknown>;
}

/**
 * Wires `.NET` update calls so remote installs call `updates/install` (`{ machine }`)
 * while local installs call `updates/start`.
 */
export function createProviderUpdateOperations(
  transport: ProviderUpdateTransport
): ProviderUpdateOperations {
  return {
    resolveLabel: transport.resolveLabel,
    async check(signal: AbortSignal, machineName?: string) {
      if (machineName) {
        await transport.checkMachineUpdates(machineName, { signal });
        return buildProviderUpdateStatus(
          transport.findMachine(machineName),
          null,
          machineName,
          transport.resolveLabel
        );
      }
      const installed = await transport.fetchInstalledTools({ signal });
      return buildProviderUpdateStatus(
        transport.findMachine(),
        installed,
        'This machine',
        transport.resolveLabel
      );
    },
    async install(_provider: string, signal: AbortSignal, machineName?: string) {
      if (machineName) {
        await transport.installMachineUpdate(machineName, { signal });
        return buildProviderUpdateStatus(
          transport.findMachine(machineName),
          null,
          machineName,
          transport.resolveLabel
        );
      }
      await transport.startMachineUpdates({ signal });
      const installed = await transport.fetchInstalledTools({ signal });
      return buildProviderUpdateStatus(
        transport.findMachine(),
        installed,
        'This machine',
        transport.resolveLabel
      );
    },
    async restart(machineName?: string) {
      await transport.restartUpdatedProviders(machineName ? { machine: machineName } : {});
    }
  };
}

function isStopped(stopSignal: AbortSignal, generation: number, state: ProviderUpdateState): boolean {
  return stopSignal.aborted || generation !== state.generation;
}

/**
 * Concurrency-safe check transition: ignores overlapping checks/installs and
 * suppresses stale or aborted completions so unmounted/superseded calls never corrupt state.
 */
export async function runProviderUpdateCheck(
  state: ProviderUpdateState,
  stopSignal: AbortSignal,
  ops: ProviderUpdateOperations,
  machineName?: string
): Promise<void> {
  if (stopSignal.aborted || state.phase === 'checking' || state.phase === 'installing') return;
  const generation = ++state.generation;
  state.phase = 'checking';
  state.message = 'Checking provider adapters…';
  try {
    const status = await ops.check(stopSignal, machineName);
    if (isStopped(stopSignal, generation, state)) return;
    state.status = status;
    if (status.updating) {
      state.phase = 'installing';
      state.message =
        status.updatePercent !== null
          ? `Updating provider adapters… ${status.updatePercent}%`
          : 'Updating provider adapters…';
    } else if (status.restartRequired) {
      state.phase = 'restart';
      state.message = `Provider adapters installed. Restart ${machineName ? 'the remote server' : 'Assembly'} to use them.`;
    } else if (status.updateAvailable) {
      state.phase = 'available';
      state.message = providerVersionSummary(status, ops.resolveLabel);
    } else {
      state.phase = 'current';
      state.message =
        status.providers.length > 0
          ? 'Provider adapters are up to date.'
          : 'No installed provider adapters reported yet.';
    }
  } catch (error) {
    if (isStopped(stopSignal, generation, state)) return;
    state.phase = 'error';
    state.message = error instanceof Error ? error.message : String(error);
  } finally {
    if (stopSignal.aborted && generation === state.generation) {
      state.phase = 'idle';
      state.message = '';
    }
  }
}

/**
 * Concurrency-safe install transition: bumps generation so any in-flight check
 * cannot overwrite install progress, and leaves ownership app-wide once started.
 */
export async function runProviderUpdateInstall(
  provider: string,
  state: ProviderUpdateState,
  stopSignal: AbortSignal,
  ops: ProviderUpdateOperations,
  machineName?: string
): Promise<void> {
  if (stopSignal.aborted) return;
  if (
    state.phase === 'installing' ||
    !state.status?.providers.some((item) => item.provider === provider && item.updateAvailable)
  ) {
    return;
  }
  const generation = ++state.generation;
  const label = formatAdapterLabel(provider, ops.resolveLabel);
  state.phase = 'installing';
  state.installingProvider = provider;
  state.message = `Downloading and verifying ${label}…`;
  try {
    const status = await ops.install(provider, stopSignal, machineName);
    if (generation !== state.generation) return;
    state.status = status;
    if (status.updating) {
      state.phase = 'installing';
      state.message =
        status.updatePercent !== null
          ? `Updating ${label}… ${status.updatePercent}%`
          : `Updating ${label}…`;
    } else if (status.restartRequired) {
      state.phase = 'restart';
      state.message = `${label} installed. Restart ${machineName ? 'the remote server' : 'Assembly'} to use it.`;
    } else if (status.updateAvailable) {
      state.phase = 'available';
      state.message = providerVersionSummary(status, ops.resolveLabel);
    } else {
      state.phase = 'current';
      state.message = 'Provider adapter is up to date.';
    }
  } catch (error) {
    if (generation !== state.generation) return;
    state.phase = 'error';
    state.message = error instanceof Error ? error.message : String(error);
  } finally {
    if (generation === state.generation) {
      state.installingProvider = null;
    }
  }
}

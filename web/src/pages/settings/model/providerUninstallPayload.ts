export interface PreexistingCliHostSummary {
  machine: string;
  label: string;
  manager: string;
  cliPath: string | null;
}

export interface InspectMachineImpactLike {
  machine: string;
  label?: string | null;
  cliInstalled?: boolean;
  cliInstalledByAssembly?: boolean;
  cliManager?: string | null;
  cliPath?: string | null;
}

export interface FallbackHostLike {
  machineName: string;
  label: string;
  connected?: boolean;
  cliInstalledByAssembly?: boolean;
  manager?: string | null;
  cliPath?: string | null;
}

/**
 * Identifies individual machines with a pre-existing (non-Assembly-owned) CLI so mixed-ownership
 * multi-machine uninstalls still offer explicit opt-in consent instead of being masked by an
 * aggregate `cliInstalledByAssembly` OR flag.
 */
export function findPreexistingCliHosts(
  affectedMachines: readonly InspectMachineImpactLike[] | undefined | null,
  fallbackHosts: readonly FallbackHostLike[] | undefined | null
): PreexistingCliHostSummary[] {
  if (affectedMachines && affectedMachines.length > 0) {
    return affectedMachines
      .filter((m) => Boolean(m.cliInstalled) && !m.cliInstalledByAssembly)
      .map((m) => ({
        machine: m.machine,
        label: m.label || m.machine,
        manager: m.cliManager || 'external',
        cliPath: m.cliPath ?? null
      }));
  }
  if (fallbackHosts && fallbackHosts.length > 0) {
    return fallbackHosts
      .filter((h) => h.connected !== false && !h.cliInstalledByAssembly && Boolean(h.cliPath))
      .map((h) => ({
        machine: h.machineName,
        label: h.label,
        manager: h.manager || 'external',
        cliPath: h.cliPath ?? null
      }));
  }
  return [];
}

export interface ProviderUninstallPayloadInput {
  scope: 'provider_machine' | 'provider_all';
  machineName?: string;
  providerId: string;
  has2Components: boolean;
  componentChoice: 'adapter_only' | 'both';
  showPreexistingOptIn: boolean;
  removePreexistingCli: boolean;
  wipeAuth: boolean;
  hasBlockingSessions: boolean;
}

export interface ProviderUninstallPayload {
  scope: 'provider_all' | 'provider_machine' | 'component';
  machine: string | undefined;
  provider: string;
  component: 'adapter' | undefined;
  removePreexistingCli: boolean | undefined;
  wipeConfigAndAuth: boolean;
  stopActiveSessions: boolean;
}

/**
 * Builds the `providers/uninstall` request payload while preserving `provider_all` scope when
 * removing only the external adapter across all machines (passing `component: 'adapter'`
 * independently instead of downgrading `provider_all` to single-machine `component` scope).
 */
export function buildProviderUninstallPayload(
  input: ProviderUninstallPayloadInput
): ProviderUninstallPayload {
  const adapterOnly = input.has2Components && input.componentChoice === 'adapter_only';
  const effectiveScope: 'provider_all' | 'provider_machine' | 'component' =
    input.scope === 'provider_all'
      ? 'provider_all'
      : adapterOnly
        ? 'component'
        : input.scope;
  return {
    scope: effectiveScope,
    machine: input.scope === 'provider_all' ? undefined : input.machineName,
    provider: input.providerId,
    component: adapterOnly ? 'adapter' : undefined,
    removePreexistingCli: input.showPreexistingOptIn ? input.removePreexistingCli : undefined,
    wipeConfigAndAuth: input.wipeAuth,
    stopActiveSessions: input.hasBlockingSessions
  };
}

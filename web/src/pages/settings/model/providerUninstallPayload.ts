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

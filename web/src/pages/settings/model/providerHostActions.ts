/**
 * Pure coordination and presentation helpers for `UnifiedProviderCard`, `ProviderPowerDrawer`,
 * and `CapsuleStatusPopover`: standalone Sign out, `cli_outdated` -> `updateComponent` routing,
 * local vs remote `region_blocked` guidance, and host row state predicates.
 * Zero Svelte runes and zero `@/` runtime imports so Node unit tests exercise directly.
 */

import type {
  ProviderHostState,
  UnifiedProviderEntry,
  UnifiedProviderHost
} from './unifiedProviders.ts';

export interface ProviderHeaderCtaTransport {
  install: (
    args: {
      machine: string;
      provider: string;
      component?: 'all' | 'cli' | 'adapter' | 'missing';
      forceRepair?: boolean;
      resetCustomPath?: boolean;
    },
    options?: { signal?: AbortSignal }
  ) => Promise<unknown>;
  updateComponent: (
    args: { machine: string; provider: string; component: 'cli' | 'adapter' | 'all' },
    options?: { signal?: AbortSignal }
  ) => Promise<{
    opId: string;
    started: boolean;
    deferred?: boolean | null;
    deferReason?: string | null;
    reason?: string | null;
  }>;
  detectNow: (
    machine: string,
    provider?: string,
    options?: { signal?: AbortSignal }
  ) => Promise<unknown>;
  checkProvider?: (args: {
    entityId: string;
    machine: string;
    expectedVersion?: number;
    signal?: AbortSignal;
  }) => Promise<unknown>;
}

export type ProviderCtaExecutionResult =
  | { handled: true; statusNote: string | null }
  | { handled: false };

export interface ProviderSignOutTransport {
  signOutProvider: (
    args: { targetId: string; machine?: string },
    options?: { signal?: AbortSignal }
  ) => Promise<{ signedOut: boolean }>;
  detectNow?: (
    machine: string,
    provider?: string,
    options?: { signal?: AbortSignal }
  ) => Promise<unknown>;
  notifyProvidersChanged?: () => void;
}

export interface RegionBlockedGuidance {
  canConfigureProxy: boolean;
  ctaLabel: string;
  message: string;
}

export function hostHasRuntimeAccess(host: UnifiedProviderHost): boolean {
  return host.isInstalled || (host.state === 'error' && Boolean(host.entityId));
}

export function hostChipTone(state: ProviderHostState): 'good' | 'attention' | 'bad' | 'neutral' {
  if (state === 'signed_in' || state === 'ready') return 'good';
  if (
    state === 'needs_sign_in' ||
    state === 'detected' ||
    state === 'paused_sync' ||
    state === 'cli_outdated' ||
    state === 'custom_path_missing' ||
    state === 'region_blocked'
  ) {
    return 'attention';
  }
  if (
    state === 'cli_missing' ||
    state === 'adapter_missing' ||
    state === 'node_missing' ||
    state === 'error'
  ) {
    return 'bad';
  }
  return 'neutral';
}

export function isHostOpRunning(host: UnifiedProviderHost): boolean {
  const s = host.op?.state;
  return s === 'queued' || s === 'running' || s === 'verifying';
}

export function isHostOpFailed(host: UnifiedProviderHost): boolean {
  const s = host.op?.state;
  return s === 'failed' || s === 'blocked';
}

export function canShowHostOverflowMenu(
  entry: Pick<UnifiedProviderEntry, 'isCustom'>,
  host: Pick<UnifiedProviderHost, 'isInstalled' | 'state'>
): boolean {
  if (entry.isCustom) return false;
  return host.isInstalled || host.state === 'error';
}

export function isHostSignedIn(
  host: Pick<UnifiedProviderHost, 'supportsSignIn' | 'engineMachine' | 'entityId' | 'state' | 'record'>
): boolean {
  if (!host.supportsSignIn || !host.engineMachine || !host.entityId) return false;
  return (
    host.state === 'signed_in' ||
    host.record?.authState === 'signed_in' ||
    host.record?.authState === 'signedIn'
  );
}

export function signedInHostsForEntry(
  entry: Pick<UnifiedProviderEntry, 'isApiKey' | 'supportsSignIn' | 'hosts'>
): UnifiedProviderHost[] {
  if (entry.isApiKey || !entry.supportsSignIn) return [];
  return entry.hosts.filter((host) => isHostSignedIn(host));
}

export function regionBlockedGuidance(
  entry: Pick<UnifiedProviderEntry, 'name' | 'supportsProxy'>,
  host: Pick<UnifiedProviderHost, 'isLocal' | 'label'>
): RegionBlockedGuidance {
  if (!host.isLocal && entry.supportsProxy) {
    return {
      canConfigureProxy: true,
      ctaLabel: 'Enable US Proxy',
      message: `${entry.name} requests on ${host.label} are blocked in this region. Configure US Proxy below to route ${entry.name} through this computer.`
    };
  }
  if (host.isLocal) {
    return {
      canConfigureProxy: false,
      ctaLabel: 'Re-check',
      message: `${entry.name} is blocked in your current region. Assembly’s built-in US proxy only forwards remote machines through this computer — connect this computer to a US VPN or Tailscale exit node, then re-check.`
    };
  }
  return {
    canConfigureProxy: false,
    ctaLabel: 'Re-check',
    message: `${entry.name} is blocked in ${host.label}’s current region. Connect ${host.label} to a US VPN or Tailscale exit node, then re-check.`
  };
}

export function findProxyEligibleFailedHost(
  entry: Pick<UnifiedProviderEntry, 'supportsProxy' | 'hosts'>
): UnifiedProviderHost | null {
  if (!entry.supportsProxy) return null;
  return (
    entry.hosts.find(
      (h) =>
        !h.isLocal &&
        h.op &&
        (h.op.state === 'failed' || h.op.state === 'blocked') &&
        (h.op.recoveryAction === 'enable_proxy' || h.op.errorCode === 'region_blocked')
    ) ?? null
  );
}

export async function executeProviderHeaderCta(
  entry: UnifiedProviderEntry,
  transport: ProviderHeaderCtaTransport,
  signal?: AbortSignal
): Promise<ProviderCtaExecutionResult> {
  const cta = entry.headerCta;
  if (!cta) return { handled: false };

  if (cta.kind === 'update_component') {
    const reply = await transport.updateComponent(
      { machine: cta.machineName, provider: entry.id, component: cta.component },
      { signal }
    );
    if (signal?.aborted) return { handled: true, statusNote: null };
    if (reply.deferred) {
      return {
        handled: true,
        statusNote: reply.deferReason || 'Deferred until active sessions on this machine finish.'
      };
    }
    return {
      handled: true,
      statusNote: !reply.started && reply.reason ? reply.reason : null
    };
  }

  if (cta.kind === 'reset_custom_path') {
    await transport.install(
      { machine: cta.machineName, provider: entry.id, resetCustomPath: true },
      { signal }
    );
    return { handled: true, statusNote: null };
  }

  if (cta.kind === 'repair') {
    await transport.install(
      {
        machine: cta.machineName,
        provider: entry.id,
        component: cta.component,
        forceRepair: true
      },
      { signal }
    );
    return { handled: true, statusNote: null };
  }

  if (cta.kind === 'install_remote') {
    for (const machine of cta.missingMachines) {
      if (signal?.aborted) return { handled: true, statusNote: null };
      await transport.install({ machine, provider: entry.id }, { signal });
    }
    return { handled: true, statusNote: null };
  }

  if (cta.kind === 'region_help') {
    const host = entry.hosts.find((h) => h.machineName === cta.machineName) ?? null;
    if (host?.op && (host.op.state === 'failed' || host.op.state === 'blocked')) {
      await transport.install({ machine: cta.machineName, provider: entry.id }, { signal });
      return { handled: true, statusNote: null };
    }
    const detectMachine = host?.isLocal ? '' : cta.machineName;
    await transport.detectNow(detectMachine, entry.id, { signal });
    if (!signal?.aborted && host?.engineMachine && host.entityId && transport.checkProvider) {
      await transport.checkProvider({
        entityId: host.entityId,
        machine: host.engineMachine,
        expectedVersion: host.record?.version ?? 0,
        signal
      });
    }
    return { handled: true, statusNote: null };
  }

  return { handled: false };
}

export async function signOutProviderHosts(
  providerId: string,
  hosts: readonly UnifiedProviderHost[],
  transport: ProviderSignOutTransport,
  signal?: AbortSignal
): Promise<void> {
  const targets = hosts.filter((host) => Boolean(host.engineMachine && host.entityId));
  if (targets.length === 0) {
    throw new Error('Sign-out target is unavailable on this machine.');
  }
  for (const host of targets) {
    if (signal?.aborted) return;
    const reply = await transport.signOutProvider(
      { targetId: host.entityId!, machine: host.engineMachine! },
      { signal }
    );
    if (!reply.signedOut) {
      throw new Error('Sign-out did not complete.');
    }
    if (signal?.aborted) return;
    try {
      await transport.detectNow?.(host.isLocal ? '' : host.machineName, providerId, { signal });
    } catch {
      // SignOutAsync already triggers Engine CheckProvider; best-effort detection refresh only.
    }
  }
  if (!signal?.aborted) {
    transport.notifyProvidersChanged?.();
  }
}

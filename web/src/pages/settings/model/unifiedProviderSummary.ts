/**
 * Pure summary generation, header CTA precedence, and policy pause helpers
 * for `unifiedProviders.ts`. Zero provider-name branches.
 */

import type { ProviderCatalogRecipeDto, ProviderPolicyDto } from '@/shared/api';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';
import { isDetectionCliOutdated, isHostInstalledState } from './unifiedProviderHelpers.ts';
import type {
  ProviderHeaderCta,
  UnifiedProviderAggregateOp,
  UnifiedProviderHost,
  UnifiedProviderTone
} from './unifiedProviders.ts';

export function buildHeaderCtaAndSummary(args: {
  id: string;
  name: string;
  provisioned: boolean;
  enabled: boolean;
  hosts: readonly UnifiedProviderHost[];
  isApiKey: boolean;
  isCustom: boolean;
  supportsSignIn: boolean;
  needsApiKeyHost: UnifiedProviderHost | null;
  needsSignInHost: UnifiedProviderHost | null;
  defaultSignInHost: UnifiedProviderHost | null;
  aggregateOp: UnifiedProviderAggregateOp | null;
  recipe: ProviderCatalogRecipeDto | null;
  localLabel?: string;
}): {
  summaryText: string;
  summaryTone: UnifiedProviderTone;
  headerCta: ProviderHeaderCta | null;
  brokenAction: boolean;
} {
  const {
    name,
    provisioned,
    enabled,
    hosts,
    isApiKey,
    isCustom,
    supportsSignIn,
    needsApiKeyHost,
    needsSignInHost,
    defaultSignInHost,
    aggregateOp,
    recipe,
    localLabel = getLocalMachineLabel()
  } = args;

  if (aggregateOp && !aggregateOp.error) {
    const pctText =
      aggregateOp.percent !== null
        ? `Installing · ${aggregateOp.percent}%`
        : `Step ${aggregateOp.stepIndex} of ${aggregateOp.stepCount}`;
    return {
      summaryText: pctText,
      summaryTone: 'neutral',
      headerCta: null,
      brokenAction: false
    };
  }

  if (!provisioned && !isCustom) {
    const detected = hosts.find((h) => h.state === 'detected');
    if (detected) {
      const det = detected.detection;
      let detail = '';
      if (isDetectionCliOutdated(det) && det?.cliVersion && det.latestVersion) {
        detail = `Update available ${det.cliVersion} → ${det.latestVersion}`;
      } else if (det?.estimatedDownloadMb ?? recipe?.estimatedDownloadMb) {
        detail = `Ready to connect (~${det?.estimatedDownloadMb ?? recipe?.estimatedDownloadMb} MB download)`;
      } else {
        detail = 'Ready to connect';
      }
      return {
        summaryText: `Detected on ${detected.label} · ${detail}`,
        summaryTone: 'attention',
        headerCta: null,
        brokenAction: false
      };
    }
    return {
      summaryText: recipe?.installSummary?.trim() || 'Not set up · Installs what’s needed',
      summaryTone: 'neutral',
      headerCta: null,
      brokenAction: false
    };
  }

  if (!enabled) {
    return {
      summaryText: 'Off · hidden from chat',
      summaryTone: 'neutral',
      headerCta: null,
      brokenAction: false
    };
  }

  // Precedence 1: Broken states (STRICTLY hides Sign in!)
  const customMissingHost = hosts.find((h) => h.state === 'custom_path_missing');
  if (customMissingHost) {
    return {
      summaryText: `Configured binary path missing on ${customMissingHost.label}`,
      summaryTone: 'attention',
      headerCta: {
        kind: 'reset_custom_path',
        label: 'Reset to auto-detect',
        machineName: customMissingHost.machineName
      },
      brokenAction: true
    };
  }

  const cliMissingHost = hosts.find((h) => h.state === 'cli_missing');
  if (cliMissingHost) {
    return {
      summaryText: `${name} CLI removed on ${cliMissingHost.label}`,
      summaryTone: 'bad',
      headerCta: {
        kind: 'repair',
        label: `Reinstall ${name}`,
        machineName: cliMissingHost.machineName,
        component: 'cli',
        tone: 'bad'
      },
      brokenAction: true
    };
  }

  const adapterMissingHost = hosts.find((h) => h.state === 'adapter_missing' || h.state === 'node_missing');
  if (adapterMissingHost) {
    return {
      summaryText: `${name} integration missing on ${adapterMissingHost.label}`,
      summaryTone: 'bad',
      headerCta: {
        kind: 'repair',
        label: `Repair ${name}`,
        machineName: adapterMissingHost.machineName,
        component: 'adapter',
        tone: 'bad'
      },
      brokenAction: true
    };
  }

  const cliOutdatedHost = hosts.find((h) => h.state === 'cli_outdated');
  if (cliOutdatedHost) {
    return {
      summaryText: `${name} update required on ${cliOutdatedHost.label}`,
      summaryTone: 'attention',
      headerCta: {
        kind: 'update_component',
        label: 'Update CLI',
        machineName: cliOutdatedHost.machineName,
        component: 'cli'
      },
      brokenAction: true
    };
  }

  const regionHost =
    hosts.find((h) => h.state === 'region_blocked' && !h.isLocal && Boolean(recipe?.supportsProxy)) ??
    hosts.find((h) => h.state === 'region_blocked');
  if (regionHost) {
    const canConfigureProxy = !regionHost.isLocal && Boolean(recipe?.supportsProxy);
    return {
      summaryText: canConfigureProxy
        ? `${name} requires US proxy on ${regionHost.label}`
        : regionHost.isLocal
          ? `${name} blocked in current region · Use a US VPN or Tailscale exit node`
          : `${name} blocked in current region on ${regionHost.label} · Use a US VPN or Tailscale exit node`,
      summaryTone: 'attention',
      headerCta: canConfigureProxy
        ? {
            kind: 'enable_proxy',
            label: 'Enable US Proxy',
            machineName: regionHost.machineName
          }
        : {
            kind: 'region_help',
            label: 'Re-check',
            machineName: regionHost.machineName,
            isLocal: regionHost.isLocal
          },
      brokenAction: true
    };
  }

  const errorHosts = hosts.filter((h) => h.state === 'error');
  if (errorHosts.length > 0 && hosts.every((h) => !isHostInstalledState(h.state) || h.state === 'error')) {
    return {
      summaryText:
        hosts.length === 1
          ? 'Needs attention'
          : `Needs attention on ${errorHosts.map((h) => h.label).join(', ')}`,
      summaryTone: 'bad',
      headerCta: isCustom
        ? null
        : {
            kind: 'repair',
            label: `Repair ${name}`,
            machineName: errorHosts[0].machineName,
            component: 'all',
            tone: 'bad'
          },
      brokenAction: !isCustom
    };
  }

  // Precedence 2: API key / OAuth Sign in
  if (isApiKey && needsApiKeyHost) {
    return {
      summaryText:
        hosts.length === 1
          ? 'API key required'
          : `Set API key on ${needsApiKeyHost.label}`,
      summaryTone: 'attention',
      headerCta: { kind: 'set_api_key', label: 'Set API key', host: needsApiKeyHost },
      brokenAction: false
    };
  }

  if (!isApiKey && supportsSignIn) {
    const localUnauthed = hosts.find(
      (h) => h.isLocal && isHostInstalledState(h.state) && h.supportsSignIn && h.state !== 'signed_in'
    );
    const signInTarget = needsSignInHost ?? (localUnauthed ? (defaultSignInHost ?? localUnauthed) : null);
    if (signInTarget) {
      const signedElsewhere = hosts.filter((h) => h.state === 'signed_in');
      const label = signInTarget.isLocal ? 'Sign in' : `Sign in on ${signInTarget.label}`;
      const summary =
        signedElsewhere.length > 0 && !signInTarget.isLocal
          ? `Signed in on ${signedElsewhere[0].label} · Sign in on ${signInTarget.label}`
          : signInTarget.isLocal
            ? hosts.length === 1
              ? 'Needs sign-in'
              : `Sign in on ${localLabel}`
            : `Sign in on ${signInTarget.label}`;
      return {
        summaryText: summary,
        summaryTone: 'attention',
        headerCta: {
          kind: 'signin',
          label,
          host: signInTarget,
          primary: Boolean(needsSignInHost)
        },
        brokenAction: false
      };
    }
  }

  // Precedence 3: Install on connected remotes (skipping paused_sync & local remote-only)
  const readyHosts = hosts.filter((h) => h.state === 'signed_in' || h.state === 'ready');
  const offlineHosts = hosts.filter((h) => h.state === 'offline');
  const checkingHosts = hosts.filter((h) => h.state === 'checking' || h.state === 'syncing');
  const pausedHosts = hosts.filter((h) => h.state === 'paused_sync');
  const missingRemotes = hosts.filter((h) => !h.isLocal && h.state === 'not_installed');
  const missingLocal = hosts.find((h) => h.isLocal && h.state === 'not_installed');

  const allSigned = readyHosts.length > 0 && readyHosts.every((h) => h.state === 'signed_in');
  const statusVerb = allSigned && !isApiKey && !isCustom ? 'Signed in' : 'Ready';

  let headerCta: ProviderHeaderCta | null = null;
  if (missingRemotes.length > 0 && !isCustom) {
    headerCta = {
      kind: 'install_remote',
      label:
        missingRemotes.length === 1
          ? `Install on ${missingRemotes[0].label}`
          : `Install on ${missingRemotes.length} machines`,
      missingMachines: missingRemotes.map((h) => h.machineName)
    };
  }

  let text = 'Ready';
  if (hosts.length === 1) {
    const only = hosts[0];
    if (only.state === 'signed_in') text = isApiKey || isCustom ? 'Ready' : 'Signed in';
    else if (only.state === 'checking') text = 'Checking…';
    else if (only.state === 'syncing') text = 'Syncing…';
    else if (only.state === 'offline') text = 'Offline';
    else if (only.state === 'not_installed') text = 'Not installed';
    else if (only.state === 'paused_sync') text = `Removed on ${only.label}`;
  } else if (readyHosts.length > 0 && missingRemotes.length > 0) {
    text = `${statusVerb} on ${readyHosts.map((h) => h.label).join(' & ')} · Not on ${missingRemotes.map((h) => h.label).join(', ')}`;
  } else if (readyHosts.length > 0 && pausedHosts.length > 0) {
    text = `${statusVerb} on ${readyHosts.map((h) => h.label).join(' & ')} · removed on ${pausedHosts.map((h) => h.label).join(', ')}`;
  } else if (readyHosts.length > 0 && missingLocal) {
    text = `${statusVerb} on ${readyHosts.map((h) => h.label).join(' & ')} · Remote-only`;
  } else if (readyHosts.length === hosts.length) {
    text =
      readyHosts.length <= 2
        ? `${statusVerb} · ${readyHosts.map((h) => h.label).join(' & ')}`
        : `${statusVerb} · ${readyHosts.length} machines`;
  } else if (readyHosts.length > 0 && offlineHosts.length > 0) {
    text =
      offlineHosts.length === 1
        ? `${statusVerb} · ${offlineHosts[0].label} offline`
        : `${statusVerb} · ${offlineHosts.length} offline`;
  } else if (readyHosts.length > 0 && checkingHosts.length > 0) {
    text = `${statusVerb} · checking ${checkingHosts[0].label}…`;
  } else if (readyHosts.length > 0) {
    text = `${statusVerb} · ${readyHosts.map((h) => h.label).join(' & ')}`;
  } else if (checkingHosts.length > 0) {
    text = 'Checking…';
  } else if (offlineHosts.length > 0) {
    text = `${offlineHosts.map((h) => h.label).join(', ')} offline`;
  }

  const tone: UnifiedProviderTone =
    errorHosts.length > 0
      ? 'bad'
      : missingRemotes.length > 0
        ? 'attention'
        : readyHosts.some((h) => h.state === 'signed_in')
          ? 'good'
          : 'neutral';

  return { summaryText: text, summaryTone: tone, headerCta, brokenAction: false };
}

export function isHostPausedInPolicy(
  policy: ProviderPolicyDto | null,
  machineName: string
): boolean {
  if (!policy) return false;
  return Boolean(
    policy.machineHolds?.includes(machineName) || policy.pausedMachines?.includes(machineName)
  );
}

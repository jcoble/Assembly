/**
 * Pure host-state classification, summary generation, and header CTA precedence
 * helpers for `unifiedProviders.ts`. Zero provider-name branches.
 */

import type {
  ProviderCatalogRecipeDto,
  ProviderDetectionDto,
  ProviderPolicyDto,
  ProviderProvisionOpDto
} from '@/shared/api';
import type { ProviderRecord } from '@/entities/provider';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';
import type {
  ProviderHeaderCta,
  ProviderHostState,
  UnifiedProviderAggregateOp,
  UnifiedProviderHost,
  UnifiedProviderTone
} from './unifiedProviders';

export function isHostInstalledState(state: ProviderHostState): boolean {
  return (
    state !== 'installing' &&
    state !== 'not_installed' &&
    state !== 'paused_sync' &&
    state !== 'offline' &&
    state !== 'error' &&
    state !== 'detected' &&
    state !== 'syncing'
  );
}

export function isHostBrokenState(state: ProviderHostState): boolean {
  return (
    state === 'cli_missing' ||
    state === 'adapter_missing' ||
    state === 'node_missing' ||
    state === 'cli_outdated' ||
    state === 'custom_path_missing' ||
    state === 'region_blocked' ||
    state === 'error'
  );
}

export function hostOpRunning(op: ProviderProvisionOpDto | null | undefined): boolean {
  return Boolean(op && (op.state === 'queued' || op.state === 'running' || op.state === 'verifying'));
}

export function hostOpFailed(op: ProviderProvisionOpDto | null | undefined): boolean {
  return Boolean(op && (op.state === 'failed' || op.state === 'blocked'));
}

export function detectionBrokenKind(
  detection: ProviderDetectionDto | null,
  record: ProviderRecord | null
): UnifiedProviderHost['brokenKind'] {
  if (detection?.customPathMissing || detection?.healthCode === 'custom_path_missing' || record?.reason === 'custom_path_missing') {
    return 'custom_path_missing';
  }
  if (detection?.regionBlocked || detection?.healthCode === 'region_blocked' || record?.reason === 'region_blocked') {
    return 'region_blocked';
  }
  if (detection?.healthCode === 'cli_missing' || record?.reason === 'cli_missing') {
    return 'cli_missing';
  }
  if (detection?.healthCode === 'adapter_missing' || record?.reason === 'adapter_missing') {
    return 'adapter_missing';
  }
  if (detection?.healthCode === 'node_missing' || record?.reason === 'node_missing') {
    return 'node_missing';
  }
  if (detection?.healthCode === 'cli_outdated' || record?.reason === 'cli_outdated') {
    return 'cli_outdated';
  }
  return null;
}

export function classifyHost(args: {
  isLocal: boolean;
  connected: boolean;
  engineMachine: string | null;
  hasAgent: boolean;
  record: ProviderRecord | null;
  isCustom: boolean;
  isApiKey: boolean;
  hasKey: boolean | null;
  requiresKey: boolean;
  provisioned: boolean;
  pausedSync: boolean;
  detection: ProviderDetectionDto | null;
  op: ProviderProvisionOpDto | null;
  hostLabel: string;
}): {
  state: ProviderHostState;
  label: string;
  brokenKind: UnifiedProviderHost['brokenKind'];
} {
  const {
    isLocal,
    connected,
    engineMachine,
    hasAgent,
    record,
    isCustom,
    isApiKey,
    hasKey,
    requiresKey,
    provisioned,
    pausedSync,
    detection,
    op,
    hostLabel
  } = args;

  if (hostOpRunning(op) && op) {
    const label =
      op.percent !== null
        ? op.cancellable === false
          ? 'Finalizing…'
          : `Installing · ${op.percent}%`
        : `Step ${Math.max(1, op.stepIndex)} of ${Math.max(1, op.stepCount)}`;
    return { state: 'installing', label, brokenKind: null };
  }

  if (hostOpFailed(op) && op) {
    if (op.errorCode === 'region_blocked') {
      return { state: 'region_blocked', label: 'Region blocked', brokenKind: 'region_blocked' };
    }
    const chipLabel =
      op.errorCode === 'external_managed'
        ? 'External CLI'
        : op.kind === 'update'
          ? 'Update failed'
          : op.kind === 'uninstall'
            ? 'Uninstall failed'
            : 'Install failed';
    return {
      state: 'error',
      label: chipLabel,
      brokenKind: 'error'
    };
  }

  if (!isLocal && !connected) {
    return { state: 'offline', label: 'Offline · will sync on connect', brokenKind: null };
  }

  if (pausedSync && !isCustom) {
    const keptCli = detection?.cliStatus === 'installed' || detection?.cliStatus === 'outdated';
    return {
      state: 'paused_sync',
      label: keptCli ? `Removed on ${hostLabel} · CLI kept for terminal` : `Removed on ${hostLabel}`,
      brokenKind: null
    };
  }

  if (!provisioned && !isCustom) {
    if (detection && (detection.cliStatus === 'installed' || detection.cliStatus === 'outdated')) {
      const ver = detection.cliVersion ? `v${detection.cliVersion} found` : `Found on ${hostLabel}`;
      return { state: 'detected', label: ver, brokenKind: null };
    }
    return { state: 'not_installed', label: 'Not installed', brokenKind: null };
  }

  if (!isCustom) {
    const broken = detectionBrokenKind(detection, record);
    if (broken === 'custom_path_missing') {
      return { state: 'custom_path_missing', label: 'Configured binary path missing', brokenKind: broken };
    }
    if (broken === 'region_blocked') {
      return { state: 'region_blocked', label: 'Region blocked', brokenKind: broken };
    }
    if (broken === 'cli_missing') {
      const binLabel = detection?.cliPath ? ` (${detection.cliPath} not found)` : '';
      return { state: 'cli_missing', label: `CLI missing${binLabel}`, brokenKind: broken };
    }
    if (broken === 'adapter_missing') {
      return { state: 'adapter_missing', label: 'Integration missing', brokenKind: broken };
    }
    if (broken === 'node_missing') {
      return { state: 'node_missing', label: 'Runtime missing', brokenKind: broken };
    }
    if (broken === 'cli_outdated') {
      return { state: 'cli_outdated', label: 'CLI update required', brokenKind: broken };
    }
  }

  if (!engineMachine) {
    return { state: 'syncing', label: 'Syncing…', brokenKind: null };
  }
  if (isApiKey && requiresKey && hasKey === false) {
    return { state: 'needs_sign_in', label: 'API key required', brokenKind: null };
  }
  if (!hasAgent && !record) {
    return { state: 'not_installed', label: 'Not installed on this machine', brokenKind: null };
  }
  if (!record) {
    if (isApiKey) return { state: 'signed_in', label: 'Ready', brokenKind: null };
    return { state: 'ready', label: 'Detected', brokenKind: null };
  }
  if (record.installation === 'not_installed' || record.installation === 'notInstalled') {
    return { state: 'not_installed', label: 'Not installed on this machine', brokenKind: null };
  }

  switch (record.authState) {
    case 'signed_in':
    case 'signedIn':
      return { state: 'signed_in', label: isApiKey || isCustom ? 'Ready' : 'Signed in', brokenKind: null };
    case 'checking':
      return { state: 'checking', label: 'Checking…', brokenKind: null };
    case 'needs_sign_in':
    case 'needsSignIn':
      return isApiKey
        ? { state: 'needs_sign_in', label: 'API key required', brokenKind: null }
        : { state: 'needs_sign_in', label: 'Needs sign-in', brokenKind: null };
    case 'could_not_check':
    case 'unsupported':
      return { state: 'error', label: 'Needs attention', brokenKind: 'error' };
    case 'unverified': {
      const cleanReason = !record.reason || (isCustom && record.reason === 'version_unknown');
      if (record.checkedMs !== null && cleanReason && record.installation === 'installed') {
        return { state: 'signed_in', label: isApiKey || isCustom ? 'Ready' : 'Signed in', brokenKind: null };
      }
      return { state: 'ready', label: 'Ready', brokenKind: null };
    }
    default:
      return { state: 'ready', label: 'Ready', brokenKind: null };
  }
}

export function buildAggregateOp(
  hosts: readonly UnifiedProviderHost[],
  providerName: string
): UnifiedProviderAggregateOp | null {
  const activeHosts = hosts.filter((h) => hostOpRunning(h.op) && h.op);
  if (activeHosts.length > 0) {
    const ops = activeHosts.map((h) => h.op!);
    const numericPercents = ops.map((o) => o.percent).filter((p): p is number => typeof p === 'number');
    const percent =
      numericPercents.length === ops.length
        ? Math.round(numericPercents.reduce((sum, val) => sum + val, 0) / ops.length)
        : null;
    const primary = ops[0];
    const machineNames = activeHosts.map((h) => h.label);
    const stepText =
      ops.length === 1
        ? primary.stepText
        : `Installing ${providerName} on ${machineNames.join(' & ')} · Stage ${primary.stepIndex}/${Math.max(1, primary.stepCount)}: ${primary.stepText}`;
    return {
      stepText,
      percent,
      stepIndex: primary.stepIndex,
      stepCount: Math.max(1, primary.stepCount),
      cancellable: ops.some((o) => o.cancellable),
      error: false,
      errorDetail: null,
      recoveryAction: null,
      prereqCommand: null,
      machineNames,
      opIds: ops.map((o) => o.opId)
    };
  }

  const failedHost = hosts.find((h) => hostOpFailed(h.op) && h.op);
  if (failedHost?.op) {
    const op = failedHost.op;
    return {
      stepText: op.stepText || op.errorDetail || `Failed on ${failedHost.label}`,
      percent: op.percent,
      stepIndex: op.stepIndex,
      stepCount: Math.max(1, op.stepCount),
      cancellable: false,
      error: true,
      errorDetail: op.errorDetail ?? null,
      recoveryAction: op.recoveryAction ?? null,
      prereqCommand: op.prereqCommand ?? null,
      machineNames: [failedHost.label],
      opIds: [op.opId]
    };
  }

  return null;
}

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
      if (det?.cliStatus === 'outdated' && det.cliVersion && det.latestVersion) {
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
        kind: 'repair',
        label: 'Update CLI',
        machineName: cliOutdatedHost.machineName,
        component: 'cli',
        tone: 'attention'
      },
      brokenAction: true
    };
  }

  const regionHost = hosts.find((h) => h.state === 'region_blocked');
  if (regionHost) {
    return {
      summaryText: `${name} requires US routing here`,
      summaryTone: 'attention',
      headerCta: {
        kind: 'enable_proxy',
        label: 'Enable US Proxy & Retry',
        machineName: regionHost.machineName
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

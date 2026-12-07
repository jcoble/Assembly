/**
 * Pure host-state classification and aggregate op helpers for `unifiedProviders.ts`.
 * Zero provider-name branches.
 */

import type {
  ProviderDetectionDto,
  ProviderProvisionOpDto
} from '@/shared/api';
import type { ProviderRecord } from '@/entities/provider';
import { compareSemver } from '../../../shared/lib/semver.ts';
import type {
  ProviderHostState,
  UnifiedProviderAggregateOp,
  UnifiedProviderHost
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

export function isDetectionCliOutdated(det: ProviderDetectionDto | null | undefined): boolean {
  if (!det || det.cliStatus !== 'outdated' || !det.latestVersion) return false;
  if (det.cliVersion) {
    const cmp = compareSemver(det.latestVersion, det.cliVersion);
    if (cmp !== null) return cmp === 1;
  }
  return true;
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
    if (detection?.cliVersion && detection?.latestVersion) {
      const cmp = compareSemver(detection.latestVersion, detection.cliVersion);
      if (cmp !== null && cmp !== 1) return null;
    }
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

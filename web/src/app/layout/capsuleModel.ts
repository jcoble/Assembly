/**
 * capsuleModel.ts — Pure priority state machine for the top-left morphing capsule:
 *   • Latches Orb 2 visible whenever signal !== 'calm'; collapses cleanly to single Orb 1 when calm
 *   • Splits Track 2 (Desktop App & Remote Backends) and Track 1 (CLI & Adapter auto-updates)
 *     into independent slices so Track 1 never hides Track 2's Update button or progress
 *   • Tracks live provider provisioning ops (`provider_ops`) and Spotify-style X/5 Getting Started
 */

import type { MachineSummary } from '@/entities/machine';
import type { ProviderProvisionOpDto } from '@/shared/api';
import { getLocalMachineLabel } from '../../shared/lib/localMachineLabel.ts';

export type CapsuleSignal =
  | 'downloading'
  | 'waiting_idle'
  | 'update_ready'
  | 'attention'
  | 'onboarding'
  | 'calm';

export type CapsuleDotTone = 'amber' | 'emerald' | 'rose' | null;

export type OnboardingStepAction =
  | 'providers'
  | 'new_chat'
  | 'open_tab'
  | 'github'
  | 'add_remote';

export interface OnboardingStep {
  id: string;
  index: number;
  title: string;
  description: string;
  done: boolean;
  optional?: boolean;
  action: OnboardingStepAction;
}

export interface CapsuleUpdateSummary {
  updating: boolean;
  percent: number | null;
  cancellable: boolean;
  restartReady: string | null;
  behindCount: number;
  behindRemoteNames: string[];
  headline: string;
  detail: string;
  note: string | null;
  actionable: boolean;
}

export interface Track2UpdateSummary {
  downloading: boolean;
  percent: number | null;
  bytesDownloaded: number | null;
  bytesTotal: number | null;
  machineBreakdown: string | null;
  cancellable: boolean;
  waitingIdle: boolean;
  waitingCount: number;
  ready: boolean;
  needsDownload: boolean;
  targetVersion: string | null;
  desktopTargets: boolean;
  remoteTargetNames: string[];
  targetLabels: string[];
  primaryButtonLabel: string;
  actionable: boolean;
  note: string | null;
  failedMachines: { machine: string; reason: string }[];
}

export interface Track1ToolsSummary {
  active: boolean;
  running: boolean;
  waitingCount: number;
  summaryText: string;
  detailLabel: string | null;
  behindCount: number;
}

export interface ProviderInstallCapsuleProgress {
  active: boolean;
  percent: number | null;
  stepFraction: number;
  count: number;
}

export interface CapsuleStateInput {
  machines: readonly MachineSummary[];
  signedInProviderCount: number;
  needsSignInCount: number;
  sessionCount: number;
  secondaryTabCount: number;
  githubConnected: boolean;
  remoteMachineCount: number;
  onboardingDismissed: boolean;
  localMachineLabel?: string;
  activeProviderOps?: readonly ProviderProvisionOpDto[];
  detectedCount?: number;
  brokenProviderCount?: number;
  hasProviderAttention?: boolean;
}

export interface CapsuleState {
  signal: CapsuleSignal;
  latched: boolean;
  dotTone: CapsuleDotTone;
  orbRingFraction: number;
  update: CapsuleUpdateSummary;
  track2: Track2UpdateSummary;
  track1: Track1ToolsSummary;
  providerInstall: ProviderInstallCapsuleProgress;
  steps: OnboardingStep[];
  completedSteps: number;
  totalSteps: number;
  showOnboarding: boolean;
}

function formatToolName(raw: string): string {
  return raw
    .replace(/-agent-acp$/i, '')
    .replace(/-acp$/i, '')
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map((part) => `${part[0]?.toUpperCase() ?? ''}${part.slice(1)}`)
    .join(' ');
}

function describeBehindItems(items: readonly { kind: string; name: string }[]): string {
  const parts: string[] = [];
  if (items.some((i) => i.kind === 'desktop')) parts.push('Assembly app');
  if (items.some((i) => i.kind === 'backend')) parts.push('backend');
  const adapters = items.filter((i) => i.kind === 'adapter');
  if (adapters.length === 1) {
    parts.push(`${formatToolName(adapters[0].name)} adapter`);
  } else if (adapters.length > 1) {
    parts.push(`${adapters.length} adapters`);
  }
  const clis = items.filter((i) => i.kind === 'cli');
  if (clis.length === 1) {
    parts.push(`${formatToolName(clis[0].name)} CLI`);
  } else if (clis.length > 1) {
    parts.push(`${clis.length} CLIs`);
  }
  return parts.join(' + ') || 'update';
}

export function formatBytesMb(bytesDown: number | null | undefined, bytesTotal: number | null | undefined): string | null {
  if (typeof bytesTotal !== 'number' || bytesTotal <= 0) return null;
  const mbTotal = Math.round(bytesTotal / (1024 * 1024));
  const mbDown = typeof bytesDown === 'number' && bytesDown >= 0 ? Math.round(bytesDown / (1024 * 1024)) : 0;
  return `${mbDown} / ${mbTotal} MB`;
}

export function summarizeTrack2Updates(
  machines: readonly MachineSummary[],
  localLabel = getLocalMachineLabel()
): Track2UpdateSummary {
  let downloading = false;
  let percentSum = 0;
  let percentCount = 0;
  let bytesDownSum = 0;
  let bytesTotalSum = 0;
  let cancellable = false;
  let waitingIdle = false;
  let waitingCount = 0;
  let desktopTargets = false;
  let targetVersion: string | null = null;
  let note: string | null = null;
  const remoteTargetNames: string[] = [];
  const targetLabels: string[] = [];
  const breakdownParts: string[] = [];
  const failedMachines: { machine: string; reason: string }[] = [];
  let stagedReady = false;
  let needsDownload = false;

  for (const machine of machines) {
    const isLocal = Boolean(machine.local) || machine.kind === 'local' || !machine.name;
    const label = isLocal ? localLabel : machine.name;

    if (machine.applyWaitingIdle) {
      waitingIdle = true;
      waitingCount = Math.max(waitingCount, machine.applyWaitingCount ?? 1);
    }

    if (!machine.cantUpdate) {
      const track2Items = (machine.updates ?? []).filter(
        (item) => item.kind === 'desktop' || item.kind === 'backend'
      );
      const isItemDownloading = track2Items.some((item) => item.stageState === 'downloading');
      const isItemStaged = track2Items.some((item) => item.stageState === 'staged');
      const isItemBehind = track2Items.some((item) => item.state === 'behind');
      const failedItem = track2Items.find((item) => item.stageState === 'failed');

      if (failedItem) {
        failedMachines.push({
          machine: label,
          reason: failedItem.deferReason || machine.updateNote || 'Update failed'
        });
      }

      if (isItemDownloading || (machine.updating && (isItemBehind || track2Items.length === 0))) {
        downloading = true;
        const pct = typeof machine.updatePercent === 'number' && Number.isFinite(machine.updatePercent)
          ? Math.max(0, Math.min(100, machine.updatePercent))
          : null;
        if (pct !== null) {
          percentSum += pct;
          percentCount += 1;
          breakdownParts.push(`${label}: ${pct}%`);
        }
        if (typeof machine.bytesDownloaded === 'number' && typeof machine.bytesTotal === 'number') {
          bytesDownSum += machine.bytesDownloaded;
          bytesTotalSum += machine.bytesTotal;
        }
        if (machine.updateCancellable) cancellable = true;
        if (!note && machine.updateNote) note = machine.updateNote;
      }

      const stagedItem = track2Items.find((item) => item.stageState === 'staged' || Boolean(item.stagedVersion));
      const behindItem = track2Items.find((item) => item.state === 'behind');
      if (isLocal && (machine.restartReady || isItemStaged || stagedItem)) {
        stagedReady = true;
        desktopTargets = true;
        targetLabels.push(`${label} (App)`);
        targetVersion = targetVersion ?? machine.restartReady ?? stagedItem?.stagedVersion ?? behindItem?.wanted ?? null;
      } else if (!isLocal && (isItemStaged || stagedItem)) {
        stagedReady = true;
        remoteTargetNames.push(machine.name);
        targetLabels.push(`${label} (Backend)`);
        targetVersion = targetVersion ?? stagedItem?.stagedVersion ?? behindItem?.wanted ?? null;
      } else if (isItemBehind && !isItemDownloading) {
        needsDownload = true;
        if (isLocal) {
          desktopTargets = true;
          targetLabels.push(`${label} (App)`);
        } else if (machine.name) {
          remoteTargetNames.push(machine.name);
          targetLabels.push(`${label} (Backend)`);
        }
        targetVersion = targetVersion ?? behindItem?.wanted ?? null;
      }
    }
    if (!note && machine.restartNote) note = machine.restartNote;
  }

  const percent = percentCount > 0 ? Math.round(percentSum / percentCount) : null;
  const ready = stagedReady;
  const actionable = downloading || waitingIdle || ready || needsDownload;

  let primaryButtonLabel = 'Update & Restart';
  if (!ready && needsDownload) {
    primaryButtonLabel = 'Download update';
  } else if (!desktopTargets && remoteTargetNames.length === 1) {
    primaryButtonLabel = `Update ${remoteTargetNames[0]}`;
  } else if (!desktopTargets && remoteTargetNames.length > 1) {
    primaryButtonLabel = 'Update remotes';
  }

  return {
    downloading,
    percent,
    bytesDownloaded: bytesTotalSum > 0 ? bytesDownSum : null,
    bytesTotal: bytesTotalSum > 0 ? bytesTotalSum : null,
    machineBreakdown: breakdownParts.length > 0 ? breakdownParts.join(' · ') : null,
    cancellable,
    waitingIdle,
    waitingCount,
    ready,
    needsDownload,
    targetVersion,
    desktopTargets,
    remoteTargetNames,
    targetLabels,
    primaryButtonLabel,
    actionable,
    note,
    failedMachines
  };
}

export function summarizeTrack1Tools(
  machines: readonly MachineSummary[],
  localLabel = getLocalMachineLabel()
): Track1ToolsSummary {
  let running = false;
  let waitingCount = 0;
  let behindCount = 0;
  let currentLabel: string | null = null;
  const waitingParts: string[] = [];

  for (const machine of machines) {
    const isLocal = Boolean(machine.local) || machine.kind === 'local' || !machine.name;
    const label = isLocal ? localLabel : machine.name;
    const auto = machine.autoToolsStatus;
    if (auto) {
      if (auto.running) running = true;
      if (auto.deferredCount > 0) waitingCount += auto.deferredCount;
      if (!currentLabel && auto.currentLabel) currentLabel = auto.currentLabel;
      if (!currentLabel && auto.summary) currentLabel = auto.summary;
    }

    for (const item of machine.updates ?? []) {
      if (item.kind !== 'adapter' && item.kind !== 'cli') continue;
      if (item.stageState === 'downloading' || item.stageState === 'applying') {
        running = true;
        if (!currentLabel) currentLabel = `${formatToolName(item.name)} (${label})`;
      } else if (item.stageState === 'waiting_idle') {
        waitingCount += 1;
        waitingParts.push(`${formatToolName(item.name)} waiting`);
      }
      if (item.state === 'behind' && item.stageState !== 'external_managed') {
        behindCount += 1;
      }
    }
  }

  const active = running || waitingCount > 0;
  let summaryText = currentLabel || '';
  if (!summaryText) {
    if (waitingParts.length > 0) {
      summaryText = waitingParts.slice(0, 2).join(' · ');
    } else if (waitingCount > 0) {
      summaryText = `${waitingCount} tool update${waitingCount === 1 ? '' : 's'} waiting on active session`;
    } else if (running) {
      summaryText = 'Updating tools in background…';
    }
  }

  return {
    active,
    running,
    waitingCount,
    summaryText,
    detailLabel: currentLabel,
    behindCount
  };
}

export function summarizeCapsuleUpdates(
  machines: readonly MachineSummary[],
  localLabel = getLocalMachineLabel()
): CapsuleUpdateSummary {
  let updating = false;
  let percentSum = 0;
  let percentCount = 0;
  let cancellable = false;
  let restartReady: string | null = null;
  let behindCount = 0;
  let note: string | null = null;
  const behindRemoteNames: string[] = [];
  const breakdown: string[] = [];

  for (const machine of machines) {
    const isLocal = Boolean(machine.local) || machine.kind === 'local' || !machine.name;
    const label = isLocal ? localLabel : machine.name;

    if (machine.updating) {
      updating = true;
      if (typeof machine.updatePercent === 'number' && Number.isFinite(machine.updatePercent)) {
        percentSum += Math.max(0, Math.min(100, machine.updatePercent));
        percentCount += 1;
      }
      if (machine.updateCancellable) cancellable = true;
      if (!note && machine.updateNote) note = machine.updateNote;
    }
    if (machine.restartReady && !restartReady) {
      restartReady = machine.restartReady;
    }
    if (!note && machine.restartNote) {
      note = machine.restartNote;
    }
    if (!machine.cantUpdate) {
      const behind = (machine.updates ?? []).filter((item) => item.state === 'behind');
      if (behind.length > 0) {
        behindCount += behind.length;
        if (!isLocal && machine.name) behindRemoteNames.push(machine.name);
        breakdown.push(`${label} (${describeBehindItems(behind)})`);
      }
    }
  }

  const percent = percentCount > 0 ? Math.round(percentSum / percentCount) : null;
  const actionable = Boolean(restartReady) || behindCount > 0;
  const headline = restartReady
    ? `Assembly ${restartReady} ready to restart`
    : behindCount > 0
      ? 'Update available'
      : 'Everything up to date';
  const detail =
    breakdown.length > 0
      ? breakdown.join(' · ')
      : restartReady
        ? 'Restart Assembly to finish installing the update.'
        : 'Assembly and connected machines are current.';

  return {
    updating,
    percent,
    cancellable,
    restartReady,
    behindCount,
    behindRemoteNames,
    headline,
    detail,
    note,
    actionable
  };
}

function summarizeProviderOps(ops: readonly ProviderProvisionOpDto[] = []): ProviderInstallCapsuleProgress {
  const activeOps = ops.filter(
    (op) => op.state === 'queued' || op.state === 'running' || op.state === 'verifying'
  );
  if (activeOps.length === 0) {
    return { active: false, percent: null, stepFraction: 0, count: 0 };
  }
  const numericPercents = activeOps
    .map((op) => op.percent)
    .filter((p): p is number => typeof p === 'number' && Number.isFinite(p));
  const percent =
    numericPercents.length === activeOps.length
      ? Math.round(numericPercents.reduce((sum, val) => sum + val, 0) / activeOps.length)
      : null;
  const stepFraction =
    activeOps.reduce((sum, op) => sum + Math.max(1, op.stepIndex) / Math.max(1, op.stepCount), 0) /
    activeOps.length;
  return {
    active: true,
    percent,
    stepFraction: Math.max(0.05, Math.min(1, stepFraction)),
    count: activeOps.length
  };
}

export function deriveCapsuleState(input: CapsuleStateInput): CapsuleState {
  const localLabel = input.localMachineLabel?.trim() || getLocalMachineLabel();
  const update = summarizeCapsuleUpdates(input.machines, localLabel);
  const track2 = summarizeTrack2Updates(input.machines, localLabel);
  const track1 = summarizeTrack1Tools(input.machines, localLabel);
  const providerInstall = summarizeProviderOps(input.activeProviderOps);

  const steps: OnboardingStep[] = [
    {
      id: 'provider',
      index: 1,
      title: 'Turn on an AI provider',
      description: 'Sign in once with your existing subscription or API key.',
      done: input.signedInProviderCount > 0,
      action: 'providers'
    },
    {
      id: 'chat',
      index: 2,
      title: 'Start your first session',
      description: 'Pick a project folder and send a prompt in Chat.',
      done: input.sessionCount > 0,
      action: 'new_chat'
    },
    {
      id: 'tab',
      index: 3,
      title: 'Split open a workspace tab',
      description: 'View files, diffs, PRs, or a live browser beside Chat.',
      done: input.secondaryTabCount > 0,
      action: 'open_tab'
    },
    {
      id: 'github',
      index: 4,
      title: 'Connect GitHub',
      description: 'Review pull requests and clone repos without extra setup.',
      done: input.githubConnected,
      optional: true,
      action: 'github'
    },
    {
      id: 'remote',
      index: 5,
      title: 'Add a remote computer',
      description: 'Work on SSH servers with auto-synced providers and files.',
      done: input.remoteMachineCount > 0,
      optional: true,
      action: 'add_remote'
    }
  ];

  const completedSteps = steps.filter((s) => s.done).length;
  const totalSteps = steps.length;
  const showOnboarding = !input.onboardingDismissed && completedSteps < totalSteps;

  const brokenCount = input.brokenProviderCount ?? 0;
  const hasAttention = input.needsSignInCount > 0 || brokenCount > 0;

  let signal: CapsuleSignal = 'calm';
  if (track2.downloading || update.updating || providerInstall.active) {
    signal = 'downloading';
  } else if (track2.waitingIdle) {
    signal = 'waiting_idle';
  } else if (track2.actionable) {
    signal = 'update_ready';
  } else if (hasAttention) {
    signal = 'attention';
  } else if (showOnboarding) {
    signal = 'onboarding';
  }

  let dotTone: CapsuleDotTone = null;
  if (brokenCount > 0) {
    dotTone = 'rose';
  } else if (signal === 'waiting_idle') {
    dotTone = 'amber';
  } else if (signal === 'update_ready') {
    dotTone = 'emerald';
  } else if (signal === 'attention' || (signal === 'onboarding' && (input.detectedCount ?? 0) > 0)) {
    dotTone = 'amber';
  }

  let orbRingFraction = 0;
  if (signal === 'downloading') {
    if (providerInstall.active && !track2.downloading) {
      orbRingFraction =
        providerInstall.percent !== null ? providerInstall.percent / 100 : providerInstall.stepFraction;
    } else {
      orbRingFraction = (track2.percent ?? update.percent ?? 25) / 100;
    }
  } else if (signal === 'waiting_idle' || signal === 'update_ready') {
    orbRingFraction = 1;
  } else if (signal === 'onboarding') {
    orbRingFraction = completedSteps / Math.max(1, totalSteps);
  }

  return {
    signal,
    latched: signal !== 'calm',
    dotTone,
    orbRingFraction,
    update,
    track2,
    track1,
    providerInstall,
    steps,
    completedSteps,
    totalSteps,
    showOnboarding
  };
}

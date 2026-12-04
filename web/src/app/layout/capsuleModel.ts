/**
 * capsuleModel.ts — Pure priority state machine for the top-left morphing capsule:
 *   • Rests cleanly as a single Orb 1 (Orb 2 glides out on hover or while latched open)
 *   • Human-readable update breakdown (never mysterious raw "3 updates" counts)
 *   • Spotify-style X/5 Getting Started progress
 */

import type { MachineSummary } from '@/entities/machine';

export type CapsuleSignal = 'downloading' | 'update_ready' | 'attention' | 'onboarding' | 'calm';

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

export interface CapsuleStateInput {
  machines: readonly MachineSummary[];
  signedInProviderCount: number;
  needsSignInCount: number;
  sessionCount: number;
  secondaryTabCount: number;
  githubConnected: boolean;
  remoteMachineCount: number;
  onboardingDismissed: boolean;
}

export interface CapsuleState {
  signal: CapsuleSignal;
  update: CapsuleUpdateSummary;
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

export function summarizeCapsuleUpdates(machines: readonly MachineSummary[]): CapsuleUpdateSummary {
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
    const label = isLocal ? 'This Mac' : machine.name;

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

export function deriveCapsuleState(input: CapsuleStateInput): CapsuleState {
  const update = summarizeCapsuleUpdates(input.machines);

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

  const hasAttention = input.needsSignInCount > 0;

  let signal: CapsuleSignal = 'calm';
  if (update.updating) {
    signal = 'downloading';
  } else if (update.actionable) {
    signal = 'update_ready';
  } else if (hasAttention) {
    signal = 'attention';
  } else if (showOnboarding) {
    signal = 'onboarding';
  }

  return {
    signal,
    update,
    steps,
    completedSteps,
    totalSteps,
    showOnboarding
  };
}

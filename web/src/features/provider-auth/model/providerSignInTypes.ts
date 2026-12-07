/**
 * Shared types and pure presentation helpers for in-app ACP provider sign-in.
 * Zero provider-name branches: all methods, labels, and states come from `.NET`.
 */

import type { ProviderSignInMethod } from '@/entities/provider';

export interface ProviderSignInTarget {
  machine: string;
  machineLabel: string;
  provider: string;
  providerName: string;
  providerTargetId: string;
  accountContext: string;
  icon?: string | null;
}

export function runnableSignInMethods(
  methods: readonly ProviderSignInMethod[]
): ProviderSignInMethod[] {
  return methods.filter((method) => method.kind === 'agent' || method.kind === 'terminal');
}

export function defaultSignInMethodId(
  methods: readonly ProviderSignInMethod[],
  current: string | null,
  preferDevice = false
): string | null {
  const runnable = runnableSignInMethods(methods);
  if (runnable.length === 0) return null;
  if (current && runnable.some((method) => method.methodId === current)) {
    return current;
  }
  const preferred = preferDevice
    ? runnable.find((method) => method.methodId.toLowerCase().includes('device'))
    : runnable.find((method) => !method.methodId.toLowerCase().includes('device'));
  return (preferred ?? runnable[0]).methodId;
}

export interface ParsedChallengeMessage {
  text: string;
  code: string | null;
}

/**
 * Parses an ACP URL-elicitation message (e.g. `"Sign in to ChatGPT and enter this code: ABCD-12345"`).
 * Suppresses messages that only repeat the challenge link, and extracts a copyable one-time code when present.
 */
export function parseChallengeMessage(
  message: string | null | undefined,
  link: string | null | undefined
): ParsedChallengeMessage | null {
  const trimmed = message?.trim() ?? '';
  if (!trimmed) return null;
  if (link && trimmed === link.trim()) return null;
  const match = /\bcode\s*:?\s*([A-Z0-9]{2,}(?:-[A-Z0-9]{2,})+|[A-Z0-9]{6,12})\b/.exec(trimmed);
  const candidate = match?.[1] ?? null;
  const code = candidate && /[\d-]/.test(candidate) ? candidate : null;
  return { text: trimmed, code };
}

export function formatSignInOperationState(state: string | null | undefined): string {
  switch (state) {
    case 'starting':
      return 'Starting sign-in…';
    case 'waiting_for_person':
      return 'Waiting for browser sign-in';
    case 'finishing':
      return 'Verifying sign-in…';
    case 'signed_in':
      return 'Signed in';
    case 'cancelled':
      return 'Sign-in cancelled';
    case 'expired':
      return 'Sign-in timed out';
    case 'failed':
      return "Couldn't complete sign-in";
    default:
      return '';
  }
}

export function formatProviderProblem(reason: string | null | undefined): string {
  if (!reason) return '';
  if (reason === 'conflict_running' || reason.startsWith('conflict_running:')) {
    const rawCount = reason.startsWith('conflict_running:')
      ? Number(reason.slice('conflict_running:'.length))
      : NaN;
    if (Number.isInteger(rawCount) && rawCount > 0) {
      return rawCount === 1
        ? 'Stop the 1 active session on this provider before signing in again.'
        : `Stop the ${rawCount} active sessions on this provider before signing in again.`;
    }
    return 'Stop active sessions on this provider before signing in again.';
  }
  switch (reason) {
    case 'not_installed':
      return 'Not installed on this machine yet.';
    case 'cannot_start':
      return "Couldn't start this provider.";
    case 'invalid_descriptor':
      return 'Provider configuration needs attention.';
    case 'timed_out':
      return 'This provider did not respond in time.';
    case 'adapter_crashed':
      return 'This provider stopped unexpectedly.';
    case 'network':
      return "Couldn't connect — check your internet connection.";
    case 'version_unknown':
      return 'Version information is currently unavailable.';
    case 'interrupted':
      return 'Sign-in was interrupted.';
    case 'adapter_error':
      return "Couldn't complete this sign-in request.";
    case 'already_running':
      return 'A sign-in is already in progress.';
    case 'version_conflict':
      return 'Status changed — please try again.';
    case 'unavailable':
      return 'This provider is currently unavailable.';
    case 'forbidden':
      return "This sign-in action isn't available on this connection.";
    case 'invalid_transition':
      return "This action doesn't apply right now.";
    default:
      return reason.replaceAll('_', ' ');
  }
}

/**
 * Pure resolution helper for global `pendingAutoSignInProvider` consumption at the root layout.
 * Opens the Sign-In modal when a newly provisioned provider settles in `needs_sign_in`,
 * clears immediately if it settled signed-in or hit a blocking error, and waits otherwise.
 */

import type { ProviderSignInTarget } from '@/features/provider-auth';
import type { UnifiedProviderEntry } from '@/pages/settings';

export type PendingAutoSignInResolution =
  | { kind: 'noop' }
  | { kind: 'wait' }
  | { kind: 'clear'; provider: string }
  | { kind: 'open'; provider: string; target: ProviderSignInTarget };

export function resolvePendingAutoSignIn(
  pendingId: string | null,
  providers: readonly UnifiedProviderEntry[]
): PendingAutoSignInResolution {
  if (!pendingId) return { kind: 'noop' };
  const entry = providers.find((p) => p.id === pendingId);
  if (!entry || entry.installing || !entry.provisioned) {
    return { kind: 'wait' };
  }
  if (entry.brokenAction || entry.aggregateOp?.error) {
    return { kind: 'clear', provider: pendingId };
  }
  if (entry.hosts.some((h) => h.state === 'checking')) {
    return { kind: 'wait' };
  }
  const signInHost = entry.needsSignInHost;
  if (signInHost?.engineMachine && signInHost.entityId) {
    return {
      kind: 'open',
      provider: pendingId,
      target: {
        machine: signInHost.engineMachine,
        machineLabel: signInHost.label,
        provider: entry.id,
        providerName: entry.name,
        providerTargetId: signInHost.entityId,
        accountContext: signInHost.accountContext,
        icon: entry.icon
      }
    };
  }
  if (entry.hosts.some((h) => h.state === 'signed_in')) {
    return { kind: 'clear', provider: pendingId };
  }
  return { kind: 'wait' };
}

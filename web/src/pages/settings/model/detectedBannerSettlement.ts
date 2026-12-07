/**
 * Pure settlement evaluation for `DetectedProvidersBanner` adoption operations.
 * Ensures the banner is NEVER dismissed before background ops settle cleanly, and stays
 * visible with a clear error message if any op fails, is blocked/cancelled, or rolls back.
 */

import type { ProviderProvisionOpDto } from '@/shared/api';
import { isOpActive } from '../../../entities/provider/model/providerOpsModel.ts';
import type { UnifiedProviderEntry } from './unifiedProviders.ts';

export interface DetectAdoptSettlementInput {
  pendingProviderIds: readonly string[];
  pendingOpIds: readonly string[];
  providers: readonly UnifiedProviderEntry[];
  opsById: Readonly<Record<string, ProviderProvisionOpDto>>;
}

export type DetectAdoptSettlementResult =
  | { status: 'idle' }
  | { status: 'pending' }
  | { status: 'failed'; errorMessage: string }
  | { status: 'succeeded' };

export function evaluateDetectAdoptSettlement(
  input: DetectAdoptSettlementInput
): DetectAdoptSettlementResult {
  const { pendingProviderIds, pendingOpIds, providers, opsById } = input;
  if (pendingProviderIds.length === 0 && pendingOpIds.length === 0) {
    return { status: 'idle' };
  }

  let anyOpActive = false;
  let failedOp: ProviderProvisionOpDto | null = null;

  for (const opId of pendingOpIds) {
    const op = opsById[opId];
    if (!op) continue;
    if (isOpActive(op)) {
      anyOpActive = true;
    } else if (!failedOp && (op.state === 'failed' || op.state === 'blocked' || op.state === 'cancelled')) {
      failedOp = op;
    }
  }

  let anyProviderInstalling = false;
  let failedProviderMessage: string | null = null;

  for (const providerId of pendingProviderIds) {
    const entry = providers.find((p) => p.id === providerId) ?? null;
    if (!entry) continue;
    if (entry.installing) {
      anyProviderInstalling = true;
      continue;
    }
    if (!failedProviderMessage) {
      if (entry.aggregateOp?.error) {
        failedProviderMessage =
          entry.aggregateOp.errorDetail || entry.aggregateOp.stepText || `Couldn't set up ${entry.name}.`;
      } else if (!entry.provisioned) {
        failedProviderMessage = `Couldn't set up ${entry.name}.`;
      }
    }
  }

  if (anyOpActive || anyProviderInstalling) {
    return { status: 'pending' };
  }

  if (failedOp) {
    const errorMessage =
      failedOp.errorDetail ||
      failedOp.stepText ||
      (failedOp.state === 'cancelled'
        ? 'Provider setup was cancelled.'
        : `Couldn't set up ${failedOp.provider}.`);
    return { status: 'failed', errorMessage };
  }

  if (failedProviderMessage) {
    return { status: 'failed', errorMessage: failedProviderMessage };
  }

  return { status: 'succeeded' };
}

/**
 * Pure state-reduction and transport coordination for `provider_ops` topic events,
 * `providers/catalog`, `providers/detectNow`, `providers/provision`, `providers/install`,
 * `providers/updateComponent`, `providers/cancelOp`, `providers/inspectUninstall`, and `providers/uninstall`.
 * Zero Svelte runes so Node unit tests exercise the exact production logic directly.
 */

import type {
  ProviderCatalogDto,
  ProviderCatalogRecipeDto,
  ProviderDetectionDto,
  ProviderPolicyDto,
  ProviderProvisionOpDto,
  TopicEvent,
  UninstallInspectionDto
} from '@/shared/api';
import { getLocalMachineLabel, setLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

export interface BatchSignInSummary {
  totalSelected: number;
  readyNames: string[];
  remainingProviderIds: string[];
}

export interface ProviderOpsSnapshot {
  catalogLoaded: boolean;
  localMachineLabel: string;
  recipes: ProviderCatalogRecipeDto[];
  policiesByProvider: Record<string, ProviderPolicyDto>;
  detectionsByKey: Record<string, ProviderDetectionDto>;
  opsByKey: Record<string, ProviderProvisionOpDto>;
  opsById: Record<string, ProviderProvisionOpDto>;
}

export function hostOpKey(machine: string, provider: string): string {
  const m = machine.trim() || 'local';
  return `${m}::${provider.trim()}`;
}

export function isOpActive(op: ProviderProvisionOpDto | null | undefined): boolean {
  if (!op) return false;
  return op.state === 'queued' || op.state === 'running' || op.state === 'verifying';
}

export function isOpFailed(op: ProviderProvisionOpDto | null | undefined): boolean {
  if (!op) return false;
  return op.state === 'failed' || op.state === 'blocked';
}

export function isOpSettledFailureOrCancel(op: ProviderProvisionOpDto | null | undefined): boolean {
  if (!op) return false;
  return op.state === 'failed' || op.state === 'blocked' || op.state === 'cancelled';
}

export function createInitialProviderOpsSnapshot(): ProviderOpsSnapshot {
  return {
    catalogLoaded: false,
    localMachineLabel: getLocalMachineLabel(),
    recipes: [],
    policiesByProvider: {},
    detectionsByKey: {},
    opsByKey: {},
    opsById: {}
  };
}

function indexOpsByKey(
  opsById: Readonly<Record<string, ProviderProvisionOpDto>>
): Record<string, ProviderProvisionOpDto> {
  const next: Record<string, ProviderProvisionOpDto> = {};
  for (const op of Object.values(opsById)) {
    const key = hostOpKey(op.machine, op.provider);
    const existing = next[key];
    if (!existing) {
      next[key] = op;
      continue;
    }
    const opActive = isOpActive(op);
    const existingActive = isOpActive(existing);
    if (opActive && !existingActive) {
      next[key] = op;
    } else if (opActive === existingActive && op.updatedMs >= existing.updatedMs) {
      next[key] = op;
    }
  }
  return next;
}

export function applyCatalogToSnapshot(
  snapshot: ProviderOpsSnapshot,
  catalog: ProviderCatalogDto
): ProviderOpsSnapshot {
  const nextLabel = catalog.localMachineLabel?.trim() || getLocalMachineLabel();
  setLocalMachineLabel(nextLabel);

  const policiesByProvider: Record<string, ProviderPolicyDto> = {};
  for (const policy of catalog.policies ?? []) {
    if (!policy?.provider) continue;
    policiesByProvider[policy.provider] = policy;
  }

  const detectionsByKey: Record<string, ProviderDetectionDto> = { ...snapshot.detectionsByKey };
  for (const det of catalog.detections ?? []) {
    if (!det?.provider) continue;
    detectionsByKey[hostOpKey(det.machine || 'local', det.provider)] = det;
  }
  if (catalog.detectionsByMachine) {
    for (const [machine, list] of Object.entries(catalog.detectionsByMachine)) {
      for (const det of list ?? []) {
        if (!det?.provider) continue;
        detectionsByKey[hostOpKey(det.machine || machine || 'local', det.provider)] = det;
      }
    }
  }

  const recipes = [...(catalog.recipes ?? [])].sort(
    (a, b) => (a.sortOrder ?? 999) - (b.sortOrder ?? 999) || a.name.localeCompare(b.name)
  );

  return {
    ...snapshot,
    catalogLoaded: true,
    localMachineLabel: nextLabel,
    recipes,
    policiesByProvider,
    detectionsByKey
  };
}

export function applyDetectionsToSnapshot(
  snapshot: ProviderOpsSnapshot,
  fallbackMachine: string,
  detections: readonly ProviderDetectionDto[]
): ProviderOpsSnapshot {
  const detectionsByKey: Record<string, ProviderDetectionDto> = { ...snapshot.detectionsByKey };
  for (const det of detections) {
    if (!det?.provider) continue;
    const machine = det.machine?.trim() || fallbackMachine.trim() || 'local';
    detectionsByKey[hostOpKey(machine, det.provider)] = { ...det, machine };
  }
  return { ...snapshot, detectionsByKey };
}

export function upsertOpsToSnapshot(
  snapshot: ProviderOpsSnapshot,
  ops: readonly ProviderProvisionOpDto[]
): ProviderOpsSnapshot {
  if (ops.length === 0) return snapshot;
  const opsById: Record<string, ProviderProvisionOpDto> = { ...snapshot.opsById };
  for (const op of ops) {
    if (!op?.opId) continue;
    const existing = opsById[op.opId];
    if (existing) {
      // Never let a stale RPC reply overwrite a newer or already-settled socket event.
      if (!isOpActive(existing) && isOpActive(op)) continue;
      if (op.updatedMs < existing.updatedMs) continue;
    }
    opsById[op.opId] = op;
  }
  return {
    ...snapshot,
    opsById,
    opsByKey: indexOpsByKey(opsById)
  };
}

export function removeOpForHostFromSnapshot(
  snapshot: ProviderOpsSnapshot,
  machine: string,
  provider: string
): ProviderOpsSnapshot {
  const targetKey = hostOpKey(machine, provider);
  const opsById: Record<string, ProviderProvisionOpDto> = {};
  for (const [id, op] of Object.entries(snapshot.opsById)) {
    if (hostOpKey(op.machine, op.provider) !== targetKey || isOpActive(op)) {
      opsById[id] = op;
    }
  }
  return {
    ...snapshot,
    opsById,
    opsByKey: indexOpsByKey(opsById)
  };
}

export function applyProvisionPolicyToSnapshot(
  snapshot: ProviderOpsSnapshot,
  provider: string,
  provisioned: boolean,
  policy?: ProviderPolicyDto
): ProviderOpsSnapshot {
  const existing = snapshot.policiesByProvider[provider];
  const nextPolicy: ProviderPolicyDto = policy ?? {
    provider,
    provisioned,
    enabled: provisioned,
    autoSyncRemotes: existing?.autoSyncRemotes ?? true,
    machineHolds: provisioned ? [] : (existing?.machineHolds ?? []),
    pausedMachines: provisioned ? [] : (existing?.pausedMachines ?? [])
  };
  return {
    ...snapshot,
    policiesByProvider: {
      ...snapshot.policiesByProvider,
      [provider]: nextPolicy
    }
  };
}

export interface OpSettlementEffects {
  reloadCatalog: () => Promise<ProviderCatalogDto | null>;
  refreshAgents: (machine: string) => Promise<unknown>;
  detectNow: (machine: string, provider: string) => Promise<unknown>;
  clearPendingAutoSignIn: (provider: string) => void;
  notifyProvidersChanged: () => void;
}

export function applyOpEventToSnapshot(
  snapshot: ProviderOpsSnapshot,
  event: TopicEvent<ProviderProvisionOpDto | null>
): {
  snapshot: ProviderOpsSnapshot;
  completedOps: ProviderProvisionOpDto[];
  settledFailedOrCancelledOps: ProviderProvisionOpDto[];
} {
  const completedOps: ProviderProvisionOpDto[] = [];
  const settledFailedOrCancelledOps: ProviderProvisionOpDto[] = [];

  if (event.type === 'state') {
    const opsById: Record<string, ProviderProvisionOpDto> = {};
    for (const entry of event.items) {
      const op = entry.item;
      if (!op?.opId) continue;
      const prev = snapshot.opsById[op.opId];
      opsById[op.opId] = op;
      if (prev && isOpActive(prev)) {
        if (op.state === 'completed') {
          completedOps.push(op);
        } else if (isOpSettledFailureOrCancel(op)) {
          settledFailedOrCancelledOps.push(op);
        }
      }
    }
    return {
      snapshot: {
        ...snapshot,
        opsById,
        opsByKey: indexOpsByKey(opsById)
      },
      completedOps,
      settledFailedOrCancelledOps
    };
  }

  if (event.type === 'change') {
    const opsById: Record<string, ProviderProvisionOpDto> = { ...snapshot.opsById };
    if (event.item === null || event.item === undefined) {
      delete opsById[event.key];
    } else {
      const op = event.item;
      const prev = opsById[op.opId];
      opsById[op.opId] = op;
      if (op.state === 'completed' && prev?.state !== 'completed') {
        completedOps.push(op);
      } else if (isOpSettledFailureOrCancel(op) && !isOpSettledFailureOrCancel(prev)) {
        settledFailedOrCancelledOps.push(op);
      }
    }
    return {
      snapshot: {
        ...snapshot,
        opsById,
        opsByKey: indexOpsByKey(opsById)
      },
      completedOps,
      settledFailedOrCancelledOps
    };
  }

  return { snapshot, completedOps, settledFailedOrCancelledOps };
}

/**
 * Coordinates store-level refreshes after `provider_ops` socket transitions settle:
 * completed ops reload catalog + agents + host detection; failed/blocked/cancelled ops
 * cancel any pending auto-sign-in and reload catalog + agents so backend policy rollbacks
 * revert optimistic `provisioned` state immediately while keeping failed ops for Retry/Dismiss.
 */
export async function runSettledOpSideEffects(
  completedOps: readonly ProviderProvisionOpDto[],
  settledFailedOrCancelledOps: readonly ProviderProvisionOpDto[],
  effects: OpSettlementEffects
): Promise<void> {
  for (const op of settledFailedOrCancelledOps) {
    if (op.provider) {
      effects.clearPendingAutoSignIn(op.provider);
    }
  }
  for (const op of completedOps) {
    const machineArg = op.machine === 'local' ? '' : op.machine;
    await Promise.all([
      effects.reloadCatalog(),
      effects.refreshAgents(machineArg),
      effects.detectNow(machineArg, op.provider)
    ]);
    effects.notifyProvidersChanged();
  }
  for (const op of settledFailedOrCancelledOps) {
    const machineArg = op.machine === 'local' ? '' : op.machine;
    await Promise.all([
      effects.reloadCatalog(),
      effects.refreshAgents(machineArg)
    ]);
    effects.notifyProvidersChanged();
  }
}

export function reservedProviderIdsFromRecipes(
  recipes: readonly ProviderCatalogRecipeDto[]
): ReadonlySet<string> {
  return new Set(recipes.map((r) => r.id.trim().toLowerCase()).filter(Boolean));
}

export interface ProviderOpsTransport {
  subscribeProviderOps: (
    listener: (event: TopicEvent<ProviderProvisionOpDto | null>) => void
  ) => () => void;
  fetchProviderCatalog: (options?: { signal?: AbortSignal }) => Promise<ProviderCatalogDto>;
  detectProvidersNow: (
    args?: { machine?: string; provider?: string },
    options?: { signal?: AbortSignal }
  ) => Promise<{ machine?: string; snapshot?: ProviderDetectionDto[]; detections?: ProviderDetectionDto[] }>;
  provisionProvider: (
    args: { provider: string; provisioned: boolean; updateOutdated?: boolean; machines?: string[] },
    options?: { signal?: AbortSignal }
  ) => Promise<{ policy?: ProviderPolicyDto; operations?: ProviderProvisionOpDto[] }>;
  installProvider: (
    args: {
      machine: string;
      provider: string;
      component?: 'all' | 'cli' | 'adapter' | 'missing';
      channel?: string;
      forceRepair?: boolean;
      updateOutdated?: boolean;
      resetCustomPath?: boolean;
    },
    options?: { signal?: AbortSignal }
  ) => Promise<{ opId: string; started: boolean; reason?: string | null }>;
  updateProviderComponent: (
    args: { machine: string; provider: string; component: 'cli' | 'adapter' | 'all' },
    options?: { signal?: AbortSignal }
  ) => Promise<{ opId: string; started: boolean; reason?: string | null }>;
  cancelProviderOp: (
    args: { opId: string; machine?: string },
    options?: { signal?: AbortSignal }
  ) => Promise<{ cancelled: boolean }>;
  inspectProviderUninstall: (
    args: {
      scope: 'component' | 'provider_machine' | 'provider_all' | 'remote_host';
      machine?: string;
      provider?: string;
      component?: 'cli' | 'adapter';
    },
    options?: { signal?: AbortSignal }
  ) => Promise<UninstallInspectionDto>;
  uninstallProvider: (
    args: {
      scope: 'component' | 'provider_machine' | 'provider_all';
      machine?: string;
      provider: string;
      component?: 'cli' | 'adapter';
      removePreexistingCli?: boolean;
      wipeConfigAndAuth?: boolean;
      stopActiveSessions?: boolean;
    },
    options?: { signal?: AbortSignal }
  ) => Promise<{
    operations?: ProviderProvisionOpDto[];
    offlineMachinesMarkedDisabled?: string[];
    uninstalled?: boolean;
  }>;
  onOpCompleted?: (op: ProviderProvisionOpDto) => void;
}

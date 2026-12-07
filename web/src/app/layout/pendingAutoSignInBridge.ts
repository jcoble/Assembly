/**
 * Bridges root-level reactive provider/machine stores with pure `resolvePendingAutoSignIn`
 * so `WorkbenchScreen.svelte` stays concise and `pendingAutoSignIn.ts` stays Node-testable.
 */

import { machineDirectoryStore } from '@/entities/machine';
import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
import { buildUnifiedProviders } from '@/pages/settings';
import { socketConnectionStore } from '@/shared/api';
import { resolvePendingAutoSignIn, type PendingAutoSignInResolution } from './pendingAutoSignIn';

export function resolveCurrentPendingAutoSignIn(): PendingAutoSignInResolution {
  const pendingId = providerOpsStore.pendingAutoSignInProvider;
  if (!pendingId) return { kind: 'noop' };
  const providers = buildUnifiedProviders({
    localEngineMachine: socketConnectionStore.localEngineMachine,
    machines: machineDirectoryStore.list,
    remoteEngineIds: machineDirectoryStore.engineByName,
    records: providerDirectoryStore.list,
    agentsByMachine: providerDirectoryStore.agentsByMachine,
    localInstalledAdapters: {},
    disabledIds: providerDirectoryStore.disabledIds,
    localMachineLabel: providerOpsStore.localMachineLabel,
    catalogRecipes: providerOpsStore.recipes,
    policiesByProvider: providerOpsStore.policiesByProvider,
    detectionsByKey: providerOpsStore.detectionsByKey,
    opsByKey: providerOpsStore.opsByKey,
    catalogLoaded: providerOpsStore.catalogLoaded
  });
  return resolvePendingAutoSignIn(pendingId, providers);
}

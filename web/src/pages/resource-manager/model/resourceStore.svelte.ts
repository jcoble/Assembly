import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { resourceService } from './resourceService.ts';
import type { DiskScanReport, ResourceSnapshot } from './resourceTypes.ts';

export const resourceState = $state<{
  snapshot: ResourceSnapshot | null;
  disk: DiskScanReport | null;
  loading: boolean;
  diskLoading: boolean;
  error: string | null;
  unavailableReason: string | null;
  lastRefreshAt: number | null;
}>({
  snapshot: null,
  disk: null,
  loading: false,
  diskLoading: false,
  error: null,
  unavailableReason: null,
  lastRefreshAt: null
});

let refreshScope = createAbortScope();
let diskScope = createAbortScope();
let refreshGeneration = 0;
let diskScanGeneration = 0;

export function releaseResourceRefresh(): void {
  refreshGeneration += 1;
  refreshScope.dispose();
  refreshScope = createAbortScope();
  resourceState.loading = false;
  void cancelResourceRefresh();
}

async function cancelResourceRefresh(): Promise<void> {
  try {
    await resourceService.cancelRefresh();
  } catch {
    // Best-effort cleanup when panel closes.
  }
}

export async function refreshResources(): Promise<ResourceSnapshot | null> {
  const generation = ++refreshGeneration;
  const signal = refreshScope.next();
  resourceState.loading = true;
  resourceState.error = null;
  resourceState.unavailableReason = null;
  try {
    const snapshot = await resourceService.refresh(signal);
    if (signal.aborted || generation !== refreshGeneration) return resourceState.snapshot;
    resourceState.snapshot = snapshot;
    resourceState.unavailableReason = snapshot
      ? null
      : 'Resource inventory is available in the desktop app.';
    resourceState.lastRefreshAt = snapshot ? Date.now() : resourceState.lastRefreshAt;
    return snapshot;
  } catch (error) {
    if (signal.aborted || generation !== refreshGeneration) return resourceState.snapshot;
    if (error instanceof BackendGapError) {
      resourceState.unavailableReason = error.message;
      resourceState.error = null;
    } else {
      resourceState.error =
        error instanceof Error ? error.message : 'Resource inventory failed.';
    }
    return null;
  } finally {
    if (generation === refreshGeneration) resourceState.loading = false;
  }
}

export async function scanWorkspaceSpace(
  roots: Parameters<typeof resourceService.readDisk>[0]
): Promise<DiskScanReport | null> {
  const generation = ++diskScanGeneration;
  const signal = diskScope.next();
  resourceState.diskLoading = true;
  resourceState.error = null;
  try {
    const disk = await resourceService.readDisk(roots, undefined, signal);
    if (signal.aborted || generation !== diskScanGeneration) return resourceState.disk;
    resourceState.disk = disk;
    resourceState.unavailableReason = disk ? null : 'Space scans are available in the desktop app.';
    return disk;
  } catch (error) {
    if (signal.aborted || generation !== diskScanGeneration) return resourceState.disk;
    if (error instanceof BackendGapError) {
      resourceState.unavailableReason = error.message;
      resourceState.error = null;
    } else {
      resourceState.error = error instanceof Error ? error.message : 'Space scan failed.';
    }
    return null;
  } finally {
    if (generation === diskScanGeneration) resourceState.diskLoading = false;
  }
}

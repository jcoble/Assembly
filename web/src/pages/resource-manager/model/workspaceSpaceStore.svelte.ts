import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import type { DiskScanReport, ResourceDiskRoot } from './resourceTypes.ts';
import { workspaceSpaceService } from './workspaceSpaceService.ts';

export const workspaceSpaceState = $state<{
  report: DiskScanReport | null;
  scanning: boolean;
  error: string | null;
  unavailableReason: string | null;
}>({ report: null, scanning: false, error: null, unavailableReason: null });

let scanScope = createAbortScope();
let scanGeneration = 0;

export function releaseWorkspaceSpaceScan(): void {
  scanGeneration += 1;
  scanScope.dispose();
  scanScope = createAbortScope();
  workspaceSpaceState.scanning = false;
  void cancelWorkspaceSpaceScan();
}

async function cancelWorkspaceSpaceScan(): Promise<void> {
  try {
    await workspaceSpaceService.cancel();
  } catch {
    // Best-effort cancellation on unmount.
  }
}

export async function scanWorkspaceSpaceRoots(
  roots: ResourceDiskRoot[]
): Promise<DiskScanReport | null> {
  const generation = ++scanGeneration;
  const signal = scanScope.next();
  workspaceSpaceState.scanning = true;
  workspaceSpaceState.error = null;
  workspaceSpaceState.unavailableReason = null;
  try {
    const report = await workspaceSpaceService.scan(roots, signal);
    if (signal.aborted || generation !== scanGeneration) return workspaceSpaceState.report;
    workspaceSpaceState.report = report;
    return report;
  } catch (error) {
    if (signal.aborted || generation !== scanGeneration) return workspaceSpaceState.report;
    if (error instanceof BackendGapError) {
      workspaceSpaceState.unavailableReason = error.message;
      workspaceSpaceState.error = null;
    } else {
      workspaceSpaceState.error = error instanceof Error ? error.message : 'Space scan failed.';
    }
    return null;
  } finally {
    if (generation === scanGeneration) workspaceSpaceState.scanning = false;
  }
}

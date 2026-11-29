import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  readResourceDiskUsage,
  reclaimResourceDiskEntry
} from '../api/resourceManagerSocket.ts';
import type { DiskUsageEntry, DiskUsageReport } from './resourceDiskTypes.ts';
import { buildReclaimRequest } from './resourceDiskViewModel.ts';

export const resourceDiskState = $state<{
  report: DiskUsageReport | null;
  loading: boolean;
  error: string | null;
  unavailableReason: string | null;
}>({
  report: null,
  loading: false,
  error: null,
  unavailableReason: null
});

export const resourceReclaimState = $state<{
  entry: DiskUsageEntry | null;
  busy: boolean;
  error: string | null;
  receipt: string | null;
}>({
  entry: null,
  busy: false,
  error: null,
  receipt: null
});

let loadScope = createAbortScope();
let reclaimScope = createAbortScope();
let loadInFlight: Promise<DiskUsageReport | null> | null = null;

export function releaseResourceDiskRequests(): void {
  loadScope.dispose();
  loadScope = createAbortScope();
  reclaimScope.dispose();
  reclaimScope = createAbortScope();
  loadInFlight = null;
  resourceDiskState.loading = false;
}

export async function loadResourceDiskUsage(refresh = false): Promise<DiskUsageReport | null> {
  if (loadInFlight) return await loadInFlight;
  resourceDiskState.loading = true;
  resourceDiskState.error = null;
  resourceDiskState.unavailableReason = null;
  const signal = loadScope.next();
  loadInFlight = loadResourceDiskUsageOnce(refresh, signal);
  return await loadInFlight;
}

async function loadResourceDiskUsageOnce(
  refresh: boolean,
  signal: AbortSignal
): Promise<DiskUsageReport | null> {
  try {
    const report = await readResourceDiskUsage(refresh, signal);
    if (signal.aborted) return null;
    resourceDiskState.report = report;
    return report;
  } catch (error: unknown) {
    if (signal.aborted) return null;
    if (error instanceof BackendGapError) {
      resourceDiskState.unavailableReason = error.message;
      resourceDiskState.error = null;
    } else {
      resourceDiskState.error =
        error instanceof Error ? error.message : 'Disk usage could not be measured.';
    }
    return null;
  } finally {
    if (!signal.aborted) resourceDiskState.loading = false;
    loadInFlight = null;
  }
}

export function askToReclaimDiskEntry(entry: DiskUsageEntry): void {
  if (!buildReclaimRequest(entry)) return;
  resourceReclaimState.entry = entry;
  resourceReclaimState.error = null;
  resourceReclaimState.receipt = null;
}

export function cancelReclaimDiskEntry(): void {
  resourceReclaimState.entry = null;
  resourceReclaimState.busy = false;
}

export async function confirmReclaimDiskEntry(): Promise<void> {
  const entry = resourceReclaimState.entry;
  if (!entry || resourceReclaimState.busy) return;
  const request = buildReclaimRequest(entry);
  if (!request) return;
  resourceReclaimState.busy = true;
  resourceReclaimState.error = null;
  const signal = reclaimScope.next();
  try {
    const receipt = await reclaimResourceDiskEntry(request, signal);
    if (signal.aborted) return;
    resourceReclaimState.receipt =
      receipt?.message ?? 'Reclaiming disk space is available in the desktop app.';
    resourceReclaimState.entry = null;
    await loadResourceDiskUsage(true);
  } catch (error: unknown) {
    if (signal.aborted) return;
    resourceReclaimState.error =
      error instanceof Error
        ? error.message
        : String(error ?? 'That folder could not be removed.');
  } finally {
    if (!signal.aborted) resourceReclaimState.busy = false;
  }
}

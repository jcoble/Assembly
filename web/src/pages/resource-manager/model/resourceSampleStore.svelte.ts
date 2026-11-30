import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  readResourceSample,
  readResourceTotals,
  stopResourceProcessTree
} from '../api/resourceManagerSocket.ts';
import { resourceDiagnostics } from './resourceDiagnostics.svelte.ts';
import type { ResourceSample, ResourceSampleTotals } from './resourceSampleTypes.ts';
import { buildStopRequest, type ResourceStopTarget } from './resourceStopModel.ts';

export type ResourceSampleSnapshot = {
  capturedAtMs: number;
  native: ResourceSample;
  frontend: typeof resourceDiagnostics;
};

export const resourceSampleState = $state<{
  snapshot: ResourceSampleSnapshot | null;
  totals: ResourceSampleTotals | null;
  loading: boolean;
  error: string | null;
  unavailableReason: string | null;
}>({
  snapshot: null,
  totals: null,
  loading: false,
  error: null,
  unavailableReason: null
});

export const resourceManagerState = $state({ open: false });

let sampleScope = createAbortScope();
let totalsScope = createAbortScope();
let stopScope = createAbortScope();
let refreshInFlight: Promise<ResourceSampleSnapshot | null> | null = null;
let totalsRefreshInFlight: Promise<ResourceSampleTotals | null> | null = null;

export function setResourceManagerOpen(open: boolean): void {
  resourceManagerState.open = open;
  if (!open) {
    disposeResourceSampleRequests();
  }
}

export function toggleResourceManager(): void {
  setResourceManagerOpen(!resourceManagerState.open);
}

export function disposeResourceSampleRequests(): void {
  sampleScope.dispose();
  sampleScope = createAbortScope();
  totalsScope.dispose();
  totalsScope = createAbortScope();
  stopScope.dispose();
  stopScope = createAbortScope();
  refreshInFlight = null;
  totalsRefreshInFlight = null;
  resourceSampleState.loading = false;
}

export async function refreshResourceSample(): Promise<ResourceSampleSnapshot | null> {
  if (refreshInFlight) return await refreshInFlight;
  resourceSampleState.loading = true;
  resourceSampleState.error = null;
  resourceSampleState.unavailableReason = null;
  const signal = sampleScope.next();
  refreshInFlight = refreshResourceSampleOnce(signal);
  return await refreshInFlight;
}

async function refreshResourceSampleOnce(
  signal: AbortSignal
): Promise<ResourceSampleSnapshot | null> {
  try {
    const native = await readResourceSample(signal);
    if (signal.aborted) return null;
    const snapshot = native
      ? ({
          capturedAtMs: native.generatedAtMs,
          native,
          frontend: resourceDiagnostics
        } satisfies ResourceSampleSnapshot)
      : null;
    resourceSampleState.snapshot = snapshot;
    resourceSampleState.totals = native?.totals ?? null;
    return snapshot;
  } catch (error: unknown) {
    if (signal.aborted) return null;
    if (error instanceof BackendGapError) {
      resourceSampleState.unavailableReason = error.message;
      resourceSampleState.error = null;
    } else {
      resourceSampleState.error =
        error instanceof Error ? error.message : 'Resource usage could not be read.';
    }
    return null;
  } finally {
    if (!signal.aborted) resourceSampleState.loading = false;
    refreshInFlight = null;
  }
}

export async function refreshResourceTotals(): Promise<ResourceSampleTotals | null> {
  if (totalsRefreshInFlight) return await totalsRefreshInFlight;
  const signal = totalsScope.next();
  totalsRefreshInFlight = refreshResourceTotalsOnce(signal);
  return await totalsRefreshInFlight;
}

async function refreshResourceTotalsOnce(
  signal: AbortSignal
): Promise<ResourceSampleTotals | null> {
  try {
    const totals = await readResourceTotals(signal);
    if (signal.aborted) return null;
    if (totals) resourceSampleState.totals = totals;
    return totals;
  } catch (error: unknown) {
    if (signal.aborted) return null;
    if (error instanceof BackendGapError) {
      resourceSampleState.unavailableReason = error.message;
      resourceSampleState.error = null;
    } else {
      resourceSampleState.error =
        error instanceof Error ? error.message : 'Resource usage could not be read.';
    }
    return null;
  } finally {
    totalsRefreshInFlight = null;
  }
}

export const resourceStopState = $state<{
  target: ResourceStopTarget | null;
  busy: boolean;
  error: string | null;
  receipt: string | null;
}>({
  target: null,
  busy: false,
  error: null,
  receipt: null
});

export function askToStopResource(target: ResourceStopTarget): void {
  resourceStopState.target = target;
  resourceStopState.error = null;
  resourceStopState.receipt = null;
}

export function cancelStopResource(): void {
  resourceStopState.target = null;
  resourceStopState.busy = false;
}

export async function confirmStopResource(): Promise<void> {
  const target = resourceStopState.target;
  if (!target || resourceStopState.busy) return;
  resourceStopState.busy = true;
  resourceStopState.error = null;
  const signal = stopScope.next();
  try {
    const receipt = await stopResourceProcessTree(buildStopRequest(target), signal);
    if (signal.aborted) return;
    resourceStopState.receipt = receipt?.message ?? 'Stopping is available in the desktop app.';
    resourceStopState.target = null;
    await refreshResourceSample();
  } catch (error: unknown) {
    if (signal.aborted) return;
    resourceStopState.error =
      error instanceof Error ? error.message : String(error ?? 'That could not be stopped.');
  } finally {
    if (!signal.aborted) resourceStopState.busy = false;
  }
}

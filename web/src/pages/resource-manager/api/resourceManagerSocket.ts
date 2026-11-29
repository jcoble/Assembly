/**
 * resourceManagerSocket.ts — typed `backendGap()` endpoints for host CPU/RAM/RSS,
 * workspace disk scanners, and Playwright process management until .NET RPCs exist.
 */
import { backendGap } from '@/shared/api';
import type {
  PlaywrightCleanupResult,
  PlaywrightSessionInfo
} from '../model/playwrightTypes.ts';
import type {
  DiskReclaimReceipt,
  DiskReclaimRequest,
  DiskUsageReport
} from '../model/resourceDiskTypes.ts';
import type {
  ResourceSample,
  ResourceSampleTotals
} from '../model/resourceSampleTypes.ts';
import type { ResourceStopRequestBody } from '../model/resourceStopModel.ts';
import type {
  DiskScanReport,
  ResourceCleanupReceipt,
  ResourceCleanupRequest,
  ResourceCommandReceipt,
  ResourceDiskRoot,
  ResourceSnapshot,
  ResourceStopRequest,
  ResourceUnavailable
} from '../model/resourceTypes.ts';

export type ResourceStopReceipt = {
  action: string;
  rootPid: number;
  ownedId?: string;
  signal: string;
  followUpSignal: string;
  graceSeconds: number;
  stoppedPids: number[];
  alreadyGonePids: number[];
  message: string;
};

export const PROBE_PGID = -1;

export function isMissingCommandError(error: unknown): boolean {
  const message = (error instanceof Error ? error.message : String(error ?? '')).toLowerCase();
  if (!message) return false;
  return (
    message.includes('not found') ||
    message.includes('not allowed') ||
    message.includes('unknown command') ||
    message.includes('command kill_playwright_session') ||
    message.includes('not registered') ||
    message.includes('not wired in .net backend yet')
  );
}

export async function readResourceSample(
  _signal?: AbortSignal
): Promise<ResourceSample | null> {
  return backendGap('resource-manager', 'readSample', 'shell/resources/resourceSampleBackend.ts');
}

export async function readResourceTotals(
  _signal?: AbortSignal
): Promise<ResourceSampleTotals | null> {
  return backendGap('resource-manager', 'readTotals', 'shell/resources/resourceSampleBackend.ts');
}

export async function stopResourceProcessTree(
  _request: ResourceStopRequestBody,
  _signal?: AbortSignal
): Promise<ResourceStopReceipt | null> {
  return backendGap(
    'resource-manager',
    'stopProcessTree',
    'shell/resources/resourceSampleBackend.ts'
  );
}

export async function readResourceDiskUsage(
  _refresh = false,
  _signal?: AbortSignal
): Promise<DiskUsageReport | null> {
  return backendGap(
    'resource-manager',
    'readDiskUsage',
    'shell/resources/resourceSampleBackend.ts'
  );
}

export async function reclaimResourceDiskEntry(
  _request: DiskReclaimRequest,
  _signal?: AbortSignal
): Promise<DiskReclaimReceipt | null> {
  return backendGap(
    'resource-manager',
    'reclaimDiskEntry',
    'shell/resources/resourceSampleBackend.ts'
  );
}

export async function readResourceSnapshot(
  _signal?: AbortSignal
): Promise<ResourceSnapshot | null> {
  return backendGap('resource-manager', 'readSnapshot', 'shell/resources/resourceBackend.ts');
}

export async function cancelResourceSnapshot(): Promise<void> {
  return backendGap('resource-manager', 'cancelSnapshot', 'shell/resources/resourceBackend.ts');
}

export async function readResourceDiskScan(
  _roots: ResourceDiskRoot[],
  _options: { maxDepth?: number; maxEntries?: number } = {},
  _signal?: AbortSignal
): Promise<DiskScanReport | null> {
  return backendGap('resource-manager', 'readDiskScan', 'shell/resources/resourceBackend.ts');
}

export async function cancelResourceDiskScan(): Promise<void> {
  return backendGap('resource-manager', 'cancelDiskScan', 'shell/resources/resourceBackend.ts');
}

export async function stopOwnedResource(
  _request: ResourceStopRequest,
  _signal?: AbortSignal
): Promise<ResourceCommandReceipt | null> {
  return backendGap('resource-manager', 'stopOwnedResource', 'shell/resources/resourceBackend.ts');
}

export async function restartLanguageServerRoot(
  _root: string
): Promise<ResourceUnavailable | null> {
  return backendGap(
    'resource-manager',
    'restartLanguageServer',
    'shell/resources/resourceBackend.ts'
  );
}

export async function applyResourceMemoryPressure(
  _level: string
): Promise<ResourceUnavailable | null> {
  return backendGap(
    'resource-manager',
    'applyMemoryPressure',
    'shell/resources/resourceBackend.ts'
  );
}

export async function readLanguageServerLog(_root: string): Promise<ResourceUnavailable | null> {
  return backendGap(
    'resource-manager',
    'readLanguageServerLog',
    'shell/resources/resourceBackend.ts'
  );
}

export async function cleanupWorkspaceDiskEntry(
  _request: ResourceCleanupRequest,
  _signal?: AbortSignal
): Promise<ResourceCleanupReceipt | null> {
  return backendGap(
    'resource-manager',
    'cleanupWorkspaceDisk',
    'shell/resources/resourceBackend.ts'
  );
}

export async function setActiveSourceRoot(_root: string): Promise<string | null> {
  return backendGap(
    'resource-manager',
    'setActiveSourceRoot',
    'shell/resources/resourceBackend.ts'
  );
}

export async function listPlaywrightSessions(
  _signal?: AbortSignal
): Promise<PlaywrightSessionInfo[] | null> {
  return backendGap(
    'resource-manager',
    'listPlaywrightSessions',
    'shell/processes/playwrightBackend.ts'
  );
}

export async function killAllPlaywrightSessions(
  _signal?: AbortSignal
): Promise<PlaywrightCleanupResult | null> {
  return backendGap(
    'resource-manager',
    'killAllPlaywrightSessions',
    'shell/processes/playwrightBackend.ts'
  );
}

export async function killPlaywrightSession(
  _pgid: number,
  _signal?: AbortSignal
): Promise<PlaywrightCleanupResult | null> {
  return backendGap(
    'resource-manager',
    'killPlaywrightSession',
    'shell/processes/playwrightBackend.ts'
  );
}

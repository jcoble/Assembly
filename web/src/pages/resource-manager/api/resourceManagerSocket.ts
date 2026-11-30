/**
 * resourceManagerSocket.ts — live `.NET` WebSocket RPCs (`resource-manager/*`) for host CPU/RAM/RSS
 * sampling, owned process inventory, workspace disk scanners/reclaim, and Playwright process management.
 */
import { socketClient } from '@/shared/api';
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

export async function readResourceSample(signal?: AbortSignal): Promise<ResourceSample | null> {
  return await socketClient.call<ResourceSample>(
    'resource-manager',
    'readSample',
    {},
    { signal, key: 'resource-manager:sample' }
  );
}

export async function readResourceTotals(
  signal?: AbortSignal
): Promise<ResourceSampleTotals | null> {
  return await socketClient.call<ResourceSampleTotals>(
    'resource-manager',
    'readTotals',
    {},
    { signal, key: 'resource-manager:totals' }
  );
}

export async function stopResourceProcessTree(
  request: ResourceStopRequestBody,
  signal?: AbortSignal
): Promise<ResourceStopReceipt | null> {
  return await socketClient.call<ResourceStopReceipt>(
    'resource-manager',
    'stopProcessTree',
    {
      rootPid: request.rootPid,
      ...(request.ownedId !== undefined ? { ownedId: request.ownedId } : {}),
      expectedPids: request.expectedPids
    },
    { signal }
  );
}

export async function readResourceDiskUsage(
  refresh = false,
  signal?: AbortSignal
): Promise<DiskUsageReport | null> {
  return await socketClient.call<DiskUsageReport>(
    'resource-manager',
    'readDiskUsage',
    { refresh },
    { signal, key: 'resource-manager:disk-usage' }
  );
}

export async function reclaimResourceDiskEntry(
  request: DiskReclaimRequest,
  signal?: AbortSignal
): Promise<DiskReclaimReceipt | null> {
  return await socketClient.call<DiskReclaimReceipt>(
    'resource-manager',
    'reclaimDiskEntry',
    {
      path: request.path,
      category: request.category,
      expectedBytes: request.expectedBytes
    },
    { signal }
  );
}

export async function readResourceSnapshot(signal?: AbortSignal): Promise<ResourceSnapshot | null> {
  return await socketClient.call<ResourceSnapshot>(
    'resource-manager',
    'readSnapshot',
    {},
    { signal, key: 'resource-manager:snapshot' }
  );
}

export async function cancelResourceSnapshot(): Promise<void> {
  await socketClient.call('resource-manager', 'cancelSnapshot', {});
}

export async function readResourceDiskScan(
  roots: ResourceDiskRoot[],
  options: { maxDepth?: number; maxEntries?: number } = {},
  signal?: AbortSignal
): Promise<DiskScanReport | null> {
  return await socketClient.call<DiskScanReport>(
    'resource-manager',
    'readDiskScan',
    {
      roots,
      ...(options.maxDepth !== undefined ? { maxDepth: options.maxDepth } : {}),
      ...(options.maxEntries !== undefined ? { maxEntries: options.maxEntries } : {})
    },
    { signal, key: 'resource-manager:disk-scan' }
  );
}

export async function cancelResourceDiskScan(): Promise<void> {
  await socketClient.call('resource-manager', 'cancelDiskScan', {});
}

export async function stopOwnedResource(
  request: ResourceStopRequest,
  signal?: AbortSignal
): Promise<ResourceCommandReceipt | null> {
  return await socketClient.call<ResourceCommandReceipt>(
    'resource-manager',
    'stopOwnedResource',
    {
      pid: request.pid,
      expectedPgid: request.expectedPgid,
      expectedGeneration: request.expectedGeneration,
      ownerId: request.ownerId,
      expectedRoot: request.expectedRoot
    },
    { signal }
  );
}

export async function restartLanguageServerRoot(root: string): Promise<ResourceUnavailable | null> {
  return await socketClient.call<ResourceUnavailable>(
    'resource-manager',
    'restartLanguageServer',
    { root }
  );
}

export async function applyResourceMemoryPressure(
  level: string
): Promise<ResourceUnavailable | null> {
  return await socketClient.call<ResourceUnavailable>(
    'resource-manager',
    'applyMemoryPressure',
    { level }
  );
}

export async function readLanguageServerLog(root: string): Promise<ResourceUnavailable | null> {
  return await socketClient.call<ResourceUnavailable>(
    'resource-manager',
    'readLanguageServerLog',
    { root }
  );
}

export async function cleanupWorkspaceDiskEntry(
  request: ResourceCleanupRequest,
  signal?: AbortSignal
): Promise<ResourceCleanupReceipt | null> {
  return await socketClient.call<ResourceCleanupReceipt>(
    'resource-manager',
    'cleanupWorkspaceDisk',
    {
      repositoryId: request.repositoryId,
      workspaceId: request.workspaceId,
      ...(request.repositoryRoot !== undefined ? { repositoryRoot: request.repositoryRoot } : {}),
      path: request.path,
      kind: request.kind,
      protection: request.protection,
      expectedId: request.expectedId,
      expectedBytes: request.expectedBytes,
      ...(request.maxDepth !== undefined ? { maxDepth: request.maxDepth } : {}),
      ...(request.maxEntries !== undefined ? { maxEntries: request.maxEntries } : {})
    },
    { signal }
  );
}

export async function setActiveSourceRoot(root: string): Promise<string | null> {
  const result = await socketClient.call<{ root: string }>(
    'resource-manager',
    'setActiveSourceRoot',
    { root }
  );
  return result?.root ?? null;
}

export async function listPlaywrightSessions(
  signal?: AbortSignal
): Promise<PlaywrightSessionInfo[] | null> {
  return await socketClient.call<PlaywrightSessionInfo[]>(
    'resource-manager',
    'listPlaywrightSessions',
    {},
    { signal, key: 'resource-manager:playwright-list' }
  );
}

export async function killAllPlaywrightSessions(
  signal?: AbortSignal
): Promise<PlaywrightCleanupResult | null> {
  return await socketClient.call<PlaywrightCleanupResult>(
    'resource-manager',
    'killAllPlaywrightSessions',
    {},
    { signal }
  );
}

export async function killPlaywrightSession(
  pgid: number,
  signal?: AbortSignal
): Promise<PlaywrightCleanupResult | null> {
  return await socketClient.call<PlaywrightCleanupResult>(
    'resource-manager',
    'killPlaywrightSession',
    { pgid },
    { signal }
  );
}

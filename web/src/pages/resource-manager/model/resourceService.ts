import {
  applyResourceMemoryPressure,
  cancelResourceDiskScan,
  cancelResourceSnapshot,
  cleanupWorkspaceDiskEntry,
  readLanguageServerLog,
  readResourceDiskScan,
  readResourceSnapshot,
  restartLanguageServerRoot,
  setActiveSourceRoot,
  stopOwnedResource
} from '../api/resourceManagerSocket.ts';
import type {
  DiskScanReport,
  ResourceCleanupReceipt,
  ResourceCleanupRequest,
  ResourceCommandReceipt,
  ResourceDiskRoot,
  ResourceSnapshot,
  ResourceStopRequest,
  ResourceUnavailable
} from './resourceTypes.ts';

export const resourceService = {
  async refresh(signal?: AbortSignal): Promise<ResourceSnapshot | null> {
    return await readResourceSnapshot(signal);
  },
  async cancelRefresh(): Promise<void> {
    await cancelResourceSnapshot();
  },
  async readDisk(
    roots: ResourceDiskRoot[],
    options?: { maxDepth?: number; maxEntries?: number },
    signal?: AbortSignal
  ): Promise<DiskScanReport | null> {
    return await readResourceDiskScan(roots, options, signal);
  },
  async cancelDisk(): Promise<void> {
    await cancelResourceDiskScan();
  },
  async stop(
    request: ResourceStopRequest,
    signal?: AbortSignal
  ): Promise<ResourceCommandReceipt | null> {
    return await stopOwnedResource(request, signal);
  },
  async restartLanguageServer(root: string): Promise<ResourceUnavailable | null> {
    return await restartLanguageServerRoot(root);
  },
  async applyMemoryPressure(level: string): Promise<ResourceUnavailable | null> {
    return await applyResourceMemoryPressure(level);
  },
  async readLanguageServerLog(root: string): Promise<ResourceUnavailable | null> {
    return await readLanguageServerLog(root);
  },
  async cleanup(
    request: ResourceCleanupRequest,
    signal?: AbortSignal
  ): Promise<ResourceCleanupReceipt | null> {
    return await cleanupWorkspaceDiskEntry(request, signal);
  },
  async setActiveRoot(root: string): Promise<string | null> {
    return await setActiveSourceRoot(root);
  }
};

import { resourceService } from './resourceService.ts';
import type { ResourceDiskRoot } from './resourceTypes.ts';

export const workspaceSpaceService = {
  scan(roots: ResourceDiskRoot[], signal?: AbortSignal) {
    return resourceService.readDisk(roots, { maxDepth: 3, maxEntries: 2000 }, signal);
  },
  async cancel(): Promise<void> {
    await resourceService.cancelDisk();
  }
};

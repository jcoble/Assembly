import type { WorkbenchTarget } from '@/shared/routing';
import { agentCwdStore } from './agentCwdStore.svelte';
import {
  resolveWorkspaceTarget,
  type FolderViewTarget,
  type WorkspaceTargetResolution,
  type WorkspaceTargetSource
} from './agentCwdTarget';
import { sessionSelectionStore } from './sessionSelectionStore.svelte';

class SessionInspectedTargetStore {
  #folderOverride = $state<FolderViewTarget | null>(null);

  get folderOverride(): FolderViewTarget | null {
    return this.#folderOverride;
  }

  get resolution(): WorkspaceTargetResolution {
    const session = sessionSelectionStore.selected;
    return resolveWorkspaceTarget({
      folderOverride: this.#folderOverride,
      session,
      sessionBaseProjectRoot: session ? agentCwdStore.sessionBaseRootFor(session.id) : null,
      agentCwd: session ? agentCwdStore.forSession(session.id) : null,
      followMode: session ? agentCwdStore.followModeFor(session.id) : 'manual',
      autoFollow: agentCwdStore.autoFollow,
      observedProjectId: session ? agentCwdStore.resolvedProjectIdFor(session.id) : null
    });
  }

  get target(): WorkbenchTarget | null {
    return this.resolution.target;
  }

  get targetSource(): WorkspaceTargetSource {
    return this.resolution.source;
  }

  setFolderOverride(target: FolderViewTarget | null): void {
    this.#folderOverride = target;
  }

  clearFolderOverride(): void {
    this.#folderOverride = null;
  }
}

export const sessionInspectedTargetStore = new SessionInspectedTargetStore();

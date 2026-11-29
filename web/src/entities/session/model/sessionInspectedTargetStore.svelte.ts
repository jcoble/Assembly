import type { WorkbenchTarget } from '@/shared/routing';
import { sessionSelectionStore } from './sessionSelectionStore.svelte';

type FolderViewTarget = Extract<WorkbenchTarget, { kind: 'folder-view' }>;

class SessionInspectedTargetStore {
  #folderOverride = $state<FolderViewTarget | null>(null);

  get folderOverride(): FolderViewTarget | null {
    return this.#folderOverride;
  }

  get target(): WorkbenchTarget | null {
    if (this.#folderOverride) return this.#folderOverride;
    const session = sessionSelectionStore.selected;
    if (!session) return null;
    return {
      kind: 'session',
      machine: session.machine || 'local',
      sessionId: session.id,
      projectId: session.projectId ?? null,
      checkoutRoot: session.checkoutRoot ?? session.root ?? null
    };
  }

  setFolderOverride(target: FolderViewTarget | null): void {
    this.#folderOverride = target;
  }

  clearFolderOverride(): void {
    this.#folderOverride = null;
  }
}

export const sessionInspectedTargetStore = new SessionInspectedTargetStore();

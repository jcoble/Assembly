/**
 * Singleton UI request store for the unified Project Setup modal (`ProjectSetupDialog`).
 * Lives in `entities/project` so any feature or page (Rail, Projects, Right Panel, Native IPC)
 * can request project creation or folder picking without cross-feature FSD imports.
 */

import {
  closeProjectSetupRequest,
  consumeProjectSetupAutoSelectMachine,
  createInitialProjectSetupRequestState,
  isProjectSetupVisible,
  openProjectSetupRequest,
  suspendProjectSetupForAddRemote,
  suspendProjectSetupForManageRemotes,
  syncProjectSetupAddRemoteModal,
  syncProjectSetupFullFrameScreen,
  type ProjectSetupCreated,
  type ProjectSetupRequest,
  type ProjectSetupRequestState,
  type ProjectSetupSource,
  type ProjectSetupSuspendReason,
  type ProjectSetupTab
} from './projectSetupRequestState';

export type {
  ProjectSetupCreated,
  ProjectSetupRequest,
  ProjectSetupSource,
  ProjectSetupSuspendReason,
  ProjectSetupTab
};

class ProjectSetupRequestStore {
  #state = $state<ProjectSetupRequestState>(createInitialProjectSetupRequestState());

  get current(): ProjectSetupRequest | null {
    return this.#state.current;
  }

  get requestId(): number {
    return this.#state.requestId;
  }

  get isSuspended(): boolean {
    return this.#state.suspended !== null;
  }

  get suspendedReason(): ProjectSetupSuspendReason | null {
    return this.#state.suspended?.reason ?? null;
  }

  get isVisible(): boolean {
    return isProjectSetupVisible(this.#state);
  }

  get pendingAutoSelectMachine(): string | null {
    return this.#state.pendingAutoSelectMachine;
  }

  openSetup(request: Omit<Extract<ProjectSetupRequest, { mode: 'setup' }>, 'mode'>): void {
    this.#state = openProjectSetupRequest(this.#state, { mode: 'setup', ...request });
  }

  openFolderPicker(
    request: Omit<Extract<ProjectSetupRequest, { mode: 'pickFolder' }>, 'mode'>
  ): void {
    this.#state = openProjectSetupRequest(this.#state, { mode: 'pickFolder', ...request });
  }

  suspendForAddRemote(connectedRemoteNames: Iterable<string>): void {
    const next = suspendProjectSetupForAddRemote(this.#state, connectedRemoteNames);
    if (next !== this.#state) this.#state = next;
  }

  suspendForManageRemotes(): void {
    const next = suspendProjectSetupForManageRemotes(this.#state);
    if (next !== this.#state) this.#state = next;
  }

  syncAddRemoteModal(
    isAddRemoteOpen: boolean,
    connectedRemoteNames: Iterable<string>,
    fullFrameScreen: string | null = null
  ): void {
    const next = syncProjectSetupAddRemoteModal(
      this.#state,
      isAddRemoteOpen,
      connectedRemoteNames,
      fullFrameScreen
    );
    if (next !== this.#state) this.#state = next;
  }

  syncFullFrameScreen(fullFrameScreen: string | null): void {
    const next = syncProjectSetupFullFrameScreen(this.#state, fullFrameScreen);
    if (next !== this.#state) this.#state = next;
  }

  consumePendingAutoSelectMachine(): string | null {
    const { state, machine } = consumeProjectSetupAutoSelectMachine(this.#state);
    if (state !== this.#state) this.#state = state;
    return machine;
  }

  close(): void {
    const next = closeProjectSetupRequest(this.#state);
    if (next !== this.#state) this.#state = next;
  }
}

export const projectSetupRequestStore = new ProjectSetupRequestStore();

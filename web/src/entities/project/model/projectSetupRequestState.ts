/**
 * Pure suspend/resume state machine for the unified Project Setup modal (`ProjectSetupDialog`).
 * Keeps the active request identity and form draft intact when delegating to "Add remote"
 * (`AddMachineModal`) or "Manage remotes" (Settings → Connections), auto-selects only a
 * newly connected remote after "Add remote", and clears suspended state if the user navigates
 * away to another full-frame screen or starts a new setup request.
 */

export type ProjectSetupSource = 'rail' | 'composer' | 'projects' | 'right-panel' | 'command_palette';
export type ProjectSetupTab = 'existing' | 'new' | 'clone';
export type ProjectSetupCreated = { id: string; machine: string; title: string; rootPath: string };
export type ProjectSetupSuspendReason = 'add-remote' | 'manage-remotes';

export type ProjectSetupRequest =
  | {
      mode: 'setup';
      source: ProjectSetupSource;
      initialTab?: ProjectSetupTab;
      machine?: string | null;
      initialPath?: string | null;
      onCreated?: (project: ProjectSetupCreated) => void;
    }
  | {
      mode: 'pickFolder';
      source: ProjectSetupSource;
      machine: string;
      initialPath: string;
      title?: string;
      confirmLabel?: string;
      onPicked: (path: string) => void | Promise<void>;
    };

export interface ProjectSetupSuspendedState {
  readonly reason: ProjectSetupSuspendReason;
  readonly sawTargetOpen: boolean;
  readonly baselineConnectedRemotes: ReadonlySet<string>;
}

export interface ProjectSetupRequestState {
  readonly current: ProjectSetupRequest | null;
  readonly requestId: number;
  readonly suspended: ProjectSetupSuspendedState | null;
  readonly pendingAutoSelectMachine: string | null;
}

const EMPTY_REMOTE_SET: ReadonlySet<string> = new Set();

function normalizeRemoteNames(names: Iterable<string>): string[] {
  const seen = new Set<string>();
  const normalized: string[] = [];
  for (const raw of names) {
    const trimmed = raw.trim();
    if (!trimmed || trimmed === 'local' || seen.has(trimmed)) continue;
    seen.add(trimmed);
    normalized.push(trimmed);
  }
  return normalized;
}

function findNewlyConnectedRemote(
  baseline: ReadonlySet<string>,
  connectedRemoteNames: Iterable<string>
): string | null {
  let added: string | null = null;
  for (const name of normalizeRemoteNames(connectedRemoteNames)) {
    if (!baseline.has(name)) {
      added = name;
    }
  }
  return added;
}

export function createInitialProjectSetupRequestState(): ProjectSetupRequestState {
  return {
    current: null,
    requestId: 0,
    suspended: null,
    pendingAutoSelectMachine: null
  };
}

export function isProjectSetupVisible(state: ProjectSetupRequestState): boolean {
  return state.current !== null && state.suspended === null;
}

export function openProjectSetupRequest(
  state: ProjectSetupRequestState,
  request: ProjectSetupRequest
): ProjectSetupRequestState {
  return {
    current: request,
    requestId: state.requestId + 1,
    suspended: null,
    pendingAutoSelectMachine: null
  };
}

export function closeProjectSetupRequest(
  state: ProjectSetupRequestState
): ProjectSetupRequestState {
  if (
    state.current === null &&
    state.suspended === null &&
    state.pendingAutoSelectMachine === null
  ) {
    return state;
  }
  return {
    current: null,
    requestId: state.requestId,
    suspended: null,
    pendingAutoSelectMachine: null
  };
}

export function suspendProjectSetupForAddRemote(
  state: ProjectSetupRequestState,
  connectedRemoteNames: Iterable<string>
): ProjectSetupRequestState {
  if (state.current === null) return state;
  return {
    ...state,
    suspended: {
      reason: 'add-remote',
      sawTargetOpen: false,
      baselineConnectedRemotes: new Set(normalizeRemoteNames(connectedRemoteNames))
    },
    pendingAutoSelectMachine: null
  };
}

export function suspendProjectSetupForManageRemotes(
  state: ProjectSetupRequestState
): ProjectSetupRequestState {
  if (state.current === null) return state;
  return {
    ...state,
    suspended: {
      reason: 'manage-remotes',
      sawTargetOpen: false,
      baselineConnectedRemotes: EMPTY_REMOTE_SET
    },
    pendingAutoSelectMachine: null
  };
}

export function syncProjectSetupAddRemoteModal(
  state: ProjectSetupRequestState,
  isAddRemoteOpen: boolean,
  connectedRemoteNames: Iterable<string>,
  fullFrameScreen: string | null = null
): ProjectSetupRequestState {
  if (state.current === null || state.suspended?.reason !== 'add-remote') return state;

  if (isAddRemoteOpen) {
    if (state.suspended.sawTargetOpen) return state;
    return {
      ...state,
      suspended: {
        ...state.suspended,
        sawTargetOpen: true
      }
    };
  }

  if (!state.suspended.sawTargetOpen) return state;

  // If closing AddMachineModal routed straight into Settings → Connections (e.g. "Install
  // Assembly now"), hand off suspension so Settings stays unobstructed and setup resumes on close.
  if (fullFrameScreen === 'settings') {
    return {
      ...state,
      suspended: {
        reason: 'manage-remotes',
        sawTargetOpen: true,
        baselineConnectedRemotes: EMPTY_REMOTE_SET
      },
      pendingAutoSelectMachine: null
    };
  }

  return {
    ...state,
    suspended: null,
    pendingAutoSelectMachine: findNewlyConnectedRemote(
      state.suspended.baselineConnectedRemotes,
      connectedRemoteNames
    )
  };
}

export function syncProjectSetupFullFrameScreen(
  state: ProjectSetupRequestState,
  fullFrameScreen: string | null
): ProjectSetupRequestState {
  if (state.current === null || state.suspended?.reason !== 'manage-remotes') return state;

  if (fullFrameScreen === 'settings') {
    if (state.suspended.sawTargetOpen) return state;
    return {
      ...state,
      suspended: {
        ...state.suspended,
        sawTargetOpen: true
      }
    };
  }

  if (fullFrameScreen === null) {
    if (!state.suspended.sawTargetOpen) return state;
    return {
      ...state,
      suspended: null,
      pendingAutoSelectMachine: null
    };
  }

  // User navigated away from Settings to another full-frame screen: drop the suspended setup
  // so it never pops back as a zombie dialog later.
  return closeProjectSetupRequest(state);
}

export function consumeProjectSetupAutoSelectMachine(state: ProjectSetupRequestState): {
  state: ProjectSetupRequestState;
  machine: string | null;
} {
  if (state.pendingAutoSelectMachine === null) {
    return { state, machine: null };
  }
  return {
    state: {
      ...state,
      pendingAutoSelectMachine: null
    },
    machine: state.pendingAutoSelectMachine
  };
}

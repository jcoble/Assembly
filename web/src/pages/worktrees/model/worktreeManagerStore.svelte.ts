/**
 * worktreeManagerStore.svelte.ts — reactive state for the Worktrees right-panel tab.
 * Ported 1:1 from mac-command-bar/tauri-svelte-preview/src/lib/shell/worktrees/worktreeManagerStore.svelte.ts.
 */
import type { WorkbenchTarget } from '@/shared/routing';
import type { WorktreeSessionInput } from './worktreeManagerRows';
import type { ProjectWorktree, WorktreeRepositorySummary } from './worktreeRecord';

export type WorktreeActionKind = '' | 'remove' | 'clear' | 'force-remove' | 'archive';
export type BackendSupport = 'unknown' | 'available' | 'unavailable';
export type ForceRemoveSupport = BackendSupport;

export interface WorktreeManagerState {
  activated: boolean;
  target: WorkbenchTarget | null;
  root: string | null;
  projectName: string;
  worktrees: ProjectWorktree[];
  repositories: WorktreeRepositorySummary[];
  sessions: WorktreeSessionInput[];
  loading: boolean;
  error: string;
  unavailableReason: string;
  requestId: number;
  loadedAt: number | null;
  selectedPath: string;
  filter: string;
  busyPath: string;
  busyAction: WorktreeActionKind;
  actionMessage: string;
  actionError: string;
  forceRemoveSupport: ForceRemoveSupport;
  pruneSingleRowSupport: BackendSupport;
}

export const FORCE_REMOVE_UNAVAILABLE_TOOLTIP =
  'This build of the app cannot do this yet — restart the desktop app after updating.';

export function createWorktreeManagerState(): WorktreeManagerState {
  return {
    activated: false,
    target: null,
    root: null,
    projectName: '',
    worktrees: [],
    repositories: [],
    sessions: [],
    loading: false,
    error: '',
    unavailableReason: '',
    requestId: 0,
    loadedAt: null,
    selectedPath: '',
    filter: '',
    busyPath: '',
    busyAction: '',
    actionMessage: '',
    actionError: '',
    forceRemoveSupport: 'unavailable',
    pruneSingleRowSupport: 'unavailable'
  };
}

export const worktreeManager = $state<WorktreeManagerState>(createWorktreeManagerState());

export function setWorktreeManagerInput(input: {
  target: WorkbenchTarget | null;
  root: string | null;
  projectName?: string;
  sessions: WorktreeSessionInput[];
}): void {
  worktreeManager.activated = true;
  const changedFolder = worktreeManager.root !== input.root;
  worktreeManager.target = input.target;
  worktreeManager.root = input.root;
  worktreeManager.projectName = input.projectName?.trim() ?? '';
  worktreeManager.sessions = input.sessions;
  if (!changedFolder) return;
  worktreeManager.selectedPath = '';
  worktreeManager.actionMessage = '';
  worktreeManager.actionError = '';
}

export function beginWorktreeLoad(): number {
  worktreeManager.requestId += 1;
  worktreeManager.loading = true;
  worktreeManager.error = '';
  worktreeManager.unavailableReason = '';
  return worktreeManager.requestId;
}

export function applyWorktreeLoad(
  requestId: number,
  worktrees: ProjectWorktree[],
  repositories: WorktreeRepositorySummary[]
): boolean {
  if (worktreeManager.requestId !== requestId) return false;
  worktreeManager.worktrees = worktrees;
  worktreeManager.repositories = repositories;
  worktreeManager.loading = false;
  worktreeManager.error = '';
  worktreeManager.unavailableReason = '';
  worktreeManager.loadedAt = Date.now();
  return true;
}

export function failWorktreeLoad(requestId: number, message: string): boolean {
  if (worktreeManager.requestId !== requestId) return false;
  worktreeManager.loading = false;
  worktreeManager.error = message;
  return true;
}

export function cancelWorktreeLoad(requestId: number): boolean {
  if (worktreeManager.requestId !== requestId) return false;
  worktreeManager.loading = false;
  return true;
}

export function markWorktreesUnavailable(requestId: number, reason: string): boolean {
  if (worktreeManager.requestId !== requestId) return false;
  worktreeManager.worktrees = [];
  worktreeManager.repositories = [];
  worktreeManager.loading = false;
  worktreeManager.error = '';
  worktreeManager.unavailableReason = reason;
  return true;
}

export function toggleWorktreeDetail(path: string): void {
  worktreeManager.selectedPath = worktreeManager.selectedPath === path ? '' : path;
}

export function beginWorktreeAction(path: string, action: WorktreeActionKind): void {
  worktreeManager.busyPath = path;
  worktreeManager.busyAction = action;
  worktreeManager.actionMessage = '';
  worktreeManager.actionError = '';
}

export function finishWorktreeAction(message: string, worktrees?: ProjectWorktree[]): void {
  worktreeManager.busyPath = '';
  worktreeManager.busyAction = '';
  worktreeManager.actionMessage = message;
  worktreeManager.actionError = '';
  if (worktrees) worktreeManager.worktrees = worktrees;
}

export function failWorktreeAction(message: string): void {
  worktreeManager.busyPath = '';
  worktreeManager.busyAction = '';
  worktreeManager.actionError = message;
}

export function resetWorktreeManager(): void {
  Object.assign(worktreeManager, createWorktreeManagerState());
}

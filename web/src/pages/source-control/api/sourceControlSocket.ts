/**
 * Source Control page-scoped .NET WebSocket helpers for Option A Worktree + Branch switching:
 * - Loading non-prunable, non-bare worktrees (local & remote, including deleted-worktree fallback)
 * - Creating a new worktree via `worktrees/create`
 * - Switching checkouts (Engine `change_checkout` `folder` for sessions; `FolderView` switch for views)
 */

import {
  checkoutRefusalSentence,
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForProject,
  resolveExpectedSourceForTarget
} from '@/entities/git-repository';
import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
import {
  fetchGitCheckouts,
  fetchProjectWorktrees,
  isSocketAbort,
  listSessionWorktrees,
  sendEngineCommand,
  socketClient,
  socketConnectionStore,
  type ExpectedSourceDto,
  type WorktreeDto
} from '@/shared/api';
import {
  workbenchSignalsStore,
  workbenchTargetKey,
  workbenchTargetSessionField,
  type WorkbenchTarget
} from '@/shared/routing';
import {
  normalizeGitPath,
  worktreeDisplayName,
  type SourceControlWorktreeItem
} from '../model/branchPicker';

export interface CreateWorktreeRequest {
  target: WorkbenchTarget | null;
  projectId: string | null;
  root: string | null;
  branch: string;
  base?: string | null;
  createBranch?: boolean;
  path?: string | null;
}

export interface CreateWorktreeResponse {
  message: string;
  worktree: WorktreeDto;
  worktrees: WorktreeDto[];
}

export interface WorktreeSwitchHandle {
  dispose: () => void;
}

export interface WorktreeSwitchCallbacks {
  onSuccess: (message: string) => void;
  onError: (message: string, code: string | null) => void;
}

function toWorktreeItem(dto: WorktreeDto, index: number): SourceControlWorktreeItem {
  const path = normalizeGitPath(dto.path);
  const folderName = path.split('/').filter(Boolean).at(-1) ?? path;
  return {
    path,
    folderName,
    branch: dto.branch?.trim() || null,
    isMain: dto.isMain !== undefined ? Boolean(dto.isMain) : index === 0,
    isDirty: Boolean(dto.isDirty)
  };
}

function filterValidWorktrees(rows: readonly WorktreeDto[]): SourceControlWorktreeItem[] {
  const seen = new Set<string>();
  const out: SourceControlWorktreeItem[] = [];
  for (let i = 0; i < rows.length; i += 1) {
    const wt = rows[i];
    if (wt.prunable || wt.isBare) continue;
    const normalized = normalizeGitPath(wt.path);
    if (!normalized || seen.has(normalized)) continue;
    seen.add(normalized);
    out.push(toWorktreeItem(wt, i));
  }
  return out;
}

/**
 * Loads non-prunable, non-bare worktrees for the active repository.
 * Prefers `projects/worktrees` when a project ID is known so remote repos AND
 * deleted active worktrees still list every surviving checkout cleanly.
 */
export async function fetchSourceControlWorktrees(
  target: WorkbenchTarget | null,
  fallbackProjectId: string | null,
  signal?: AbortSignal
): Promise<SourceControlWorktreeItem[]> {
  const projectId = target?.projectId ?? fallbackProjectId;
  if (projectId) {
    try {
      const res = await fetchProjectWorktrees(projectId, {
        signal,
        key: `source-control:worktrees:${projectId}`
      });
      return filterValidWorktrees(res.worktrees ?? []);
    } catch (error) {
      if (signal?.aborted || isSocketAbort(error)) throw error;
      if (!target) return [];
    }
  }

  if (!target) return [];

  const sessionField = workbenchTargetSessionField(target);
  const targetKey = workbenchTargetKey(target);
  try {
    const expectedSource = await resolveExpectedSourceForTarget(target, signal);
    const res = await listSessionWorktrees(sessionField, {
      signal,
      key: `source-control:wt-list:${targetKey}`,
      expectedSource
    });
    return filterValidWorktrees(res.worktrees ?? []);
  } catch (error) {
    invalidateExpectedSourceIfStale(error, target.machine);
    if (signal?.aborted || isSocketAbort(error)) throw error;
  }

  try {
    const expectedSource =
      target.kind === 'session' ? await resolveExpectedSourceForTarget(target, signal) : null;
    const res = await fetchGitCheckouts(sessionField, {
      signal,
      key: `source-control:checkouts:${targetKey}`,
      expectedSource
    });
    const rows: WorktreeDto[] = [];
    if (res.sessionRoot) {
      rows.push({ path: res.sessionRoot, branch: null, isMain: false });
    }
    for (const wt of res.worktrees ?? []) {
      rows.push({ path: wt.path, branch: wt.branch ?? null });
    }
    return filterValidWorktrees(rows);
  } catch (error) {
    invalidateExpectedSourceIfStale(error, target.machine);
    if (signal?.aborted || isSocketAbort(error)) throw error;
    return [];
  }
}

/** Creates a new git worktree via `.NET` `worktrees/create` (local or remote). */
export async function createSourceControlWorktree(
  args: CreateWorktreeRequest,
  signal?: AbortSignal
): Promise<CreateWorktreeResponse> {
  const machine = args.target?.machine ?? 'local';
  const expectedSource =
    machine !== 'local'
      ? await resolveExpectedSourceForProject(machine, signal)
      : null;

  const payload: Record<string, unknown> = {
    branch: args.branch.trim(),
    createBranch: args.createBranch !== false
  };
  if (args.target) payload.session = workbenchTargetSessionField(args.target);
  if (args.projectId) payload.projectId = args.projectId;
  if (args.root) payload.root = args.root;
  if (args.base) payload.base = args.base;
  if (args.path) payload.path = args.path;
  if (expectedSource) payload.expectedSource = expectedSource;

  try {
    const res = await socketClient.call<CreateWorktreeResponse>('worktrees', 'create', payload, {
      signal
    });
    workbenchSignalsStore.bumpGitWorkingCopy();
    return res;
  } catch (error) {
    invalidateExpectedSourceIfStale(error, machine);
    throw error;
  }
}

function createCommandId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `${Date.now().toString(16)}-${Math.random().toString(16).slice(2)}`;
}

function observeCheckoutFolderItem(
  item: Record<string, unknown>,
  sessionId: string,
  operationId: string
): 'waiting' | 'ready' | { refused: string } {
  const id = String(item.id ?? item.entityId ?? '');
  if (id !== sessionId) return 'waiting';
  if (String(item.checkoutOperationId ?? '') !== operationId) return 'waiting';
  const state = String(item.checkoutState ?? '');
  if (state === 'ready') return 'ready';
  if (state === 'refused') {
    return { refused: String(item.checkoutReason ?? 'checkout_not_applied') };
  }
  return 'waiting';
}

/**
 * Switches the active checkout to `worktreePath`:
 * - For `folder-view` targets, switches the inspected `FolderView` cleanly (or returns to session).
 * - For `session` targets, dispatches Engine `change_checkout` (`checkoutKind: "folder"`),
 *   matching `gitSessionBranchSwitch.ts` without any raw Promise construction.
 */
export function startWorktreeCheckoutSwitch(args: {
  target: WorkbenchTarget;
  worktreePath: string;
  callbacks: WorktreeSwitchCallbacks;
}): WorktreeSwitchHandle {
  const normalizedTargetPath = normalizeGitPath(args.worktreePath);
  const label = worktreeDisplayName(normalizedTargetPath);

  if (args.target.kind === 'folder-view') {
    const selected = sessionSelectionStore.selected;
    const sessionMachine = selected?.machine || 'local';
    const sessionRoot = normalizeGitPath(selected?.checkoutRoot ?? selected?.root);
    if (
      selected &&
      args.target.machine === sessionMachine &&
      sessionRoot === normalizedTargetPath
    ) {
      sessionInspectedTargetStore.clearFolderOverride();
    } else {
      sessionInspectedTargetStore.setFolderOverride({
        kind: 'folder-view',
        machine: args.target.machine,
        projectId: args.target.projectId,
        folder: normalizedTargetPath
      });
    }
    workbenchSignalsStore.bumpGitWorkingCopy();
    args.callbacks.onSuccess(`Switched view to ${label}.`);
    return { dispose() {} };
  }

  const controller = new AbortController();
  let disposed = false;
  let finished = false;
  let engineHandle: { unsubscribe: () => void } | null = null;
  let activeCommandId = createCommandId();

  function finish(): void {
    finished = true;
    engineHandle?.unsubscribe();
    engineHandle = null;
  }

  const sessionId = args.target.sessionId;
  const wireCommand = {
    kind: 'change_checkout',
    checkoutKind: 'folder',
    branch: null,
    base: null,
    folder: normalizedTargetPath,
    createBranch: false,
    expectedHead: null
  };

  function inspectRows(rows: Record<string, unknown>[] | null | undefined): void {
    if (!rows || disposed || finished) return;
    for (const row of rows) {
      const seen = observeCheckoutFolderItem(row, sessionId, activeCommandId);
      if (seen === 'ready') {
        finish();
        workbenchSignalsStore.bumpGitWorkingCopy();
        args.callbacks.onSuccess(`Switched to ${label}.`);
        return;
      }
      if (seen !== 'waiting') {
        finish();
        args.callbacks.onError(checkoutRefusalSentence(seen.refused), seen.refused);
        return;
      }
    }
  }

  void (async () => {
    try {
      const expectedSource: ExpectedSourceDto | null = await resolveExpectedSourceForTarget(
        args.target,
        controller.signal
      );
      if (disposed || finished) return;
      const engineMachine =
        expectedSource?.machine ?? socketConnectionStore.localEngineMachine ?? '';
      if (!engineMachine) {
        finish();
        args.callbacks.onError(
          "This session's machine isn't known yet. Refresh and try again.",
          'no_machine'
        );
        return;
      }

      engineHandle = socketClient.subscribeEngine(
        { machine: engineMachine, topic: 'sessions' },
        (frame) => {
          if (disposed || finished) return;
          if (frame.type === 'snapshot') inspectRows(frame.items);
          else if (frame.type === 'events') inspectRows(frame.rows);
          else if (frame.type === 'error') {
            finish();
            args.callbacks.onError(
              frame.message || 'Could not observe checkout update.',
              'stream_error'
            );
          }
        }
      );

      const entity = await socketClient.call<Record<string, unknown> | null>(
        'engine',
        'entity',
        { entityKind: 'session', entityId: sessionId, machine: engineMachine },
        { channel: 'bulk', signal: controller.signal }
      );
      if (disposed || finished) return;
      if (!entity) {
        finish();
        args.callbacks.onError("This session isn't available.", 'session_missing');
        return;
      }
      const version = Number(entity.version ?? 0);
      const epoch = Number(entity.epoch ?? 0);

      let receipt = await sendEngineCommand(
        {
          commandId: activeCommandId,
          entityId: sessionId,
          expectedVersion: version,
          epoch,
          machine: engineMachine,
          command: wireCommand
        },
        { signal: controller.signal }
      );
      if (disposed || finished) return;

      if (
        !receipt.applied &&
        receipt.error === 'version_conflict' &&
        receipt.version !== undefined
      ) {
        activeCommandId = createCommandId();
        receipt = await sendEngineCommand(
          {
            commandId: activeCommandId,
            entityId: sessionId,
            expectedVersion: receipt.version,
            epoch: receipt.epoch ?? epoch,
            machine: engineMachine,
            command: wireCommand
          },
          { signal: controller.signal }
        );
      }

      if (disposed || finished) return;
      if (!receipt.applied) {
        const code = receipt.error ?? 'checkout_not_applied';
        finish();
        args.callbacks.onError(checkoutRefusalSentence(code), code);
        return;
      }

      const refreshed = await socketClient.call<Record<string, unknown> | null>(
        'engine',
        'entity',
        { entityKind: 'session', entityId: sessionId, machine: engineMachine },
        { channel: 'bulk', signal: controller.signal }
      );
      if (refreshed) inspectRows([refreshed]);
    } catch (error) {
      invalidateExpectedSourceIfStale(error, args.target.machine);
      if (disposed || finished) return;
      finish();
      args.callbacks.onError(
        error instanceof Error ? error.message : String(error),
        null
      );
    }
  })();

  return {
    dispose() {
      disposed = true;
      controller.abort();
      finish();
    }
  };
}

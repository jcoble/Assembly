/**
 * Switching or creating a branch on a session routes through Engine `change_checkout`
 * (mirroring desktop/src/features/source_control/panel/branch_checkout.rs).
 * Folder-views have no session in Engine and call `git/switchBranch` directly.
 */
import {
  sendEngineCommand,
  socketClient,
  socketConnectionStore,
  switchGitBranch,
  type ExpectedSourceDto,
  type GitWriteResultDto
} from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import { workbenchTargetSessionField } from '@/shared/routing';

export function checkoutRefusalSentence(reason: string): string {
  switch (reason) {
    case 'forbidden':
      return "This session can't change checkout from here.";
    case 'bad_args':
      return "That branch or folder can't be used.";
    case 'busy':
      return "The session is busy. Try again when it's idle.";
    case 'writer_elsewhere':
      return "Another window is driving this session, so it can't change checkout here.";
    case 'checkout_pending':
    case 'checkout_busy':
      return 'A checkout change is already in progress.';
    case 'checkout_conflict':
      return 'Uncommitted changes would be overwritten. Commit or stash them first.';
    case 'checkout_not_applied':
      return "The checkout didn't change.";
    case 'checkout_outcome_unknown':
      return 'The checkout may have changed. Refresh to see where it is.';
    case 'checkout_root_changed':
      return "The session's folder changed. Refresh and try again.";
    case 'folder_unavailable':
      return "That folder isn't available.";
    case 'head_changed':
      return 'The branch moved since this was read. Refresh and try again.';
    case 'invalid_branch':
      return "That isn't a valid branch name.";
    case 'invalid_base':
      return "That base can't be used for a new branch.";
    case 'not_git':
      return "This folder isn't a git repository.";
    case 'version_conflict':
      return 'The session just changed. Try again.';
    case 'unsupported_resume':
      return "This session's agent can't keep its conversation in another checkout.";
    case 'worktree_collision':
    case 'worktree_refused':
    case 'worktree_root_unavailable':
    case 'worktrees_unavailable':
      return "A worktree couldn't be set up for that branch.";
    default:
      return reason;
  }
}

export interface BranchSwitchCallbacks {
  onSuccess: (message: string, writeResult?: GitWriteResultDto) => void;
  onError: (message: string) => void;
}

export interface BranchSwitchHandle {
  dispose: () => void;
}

function createCommandId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `${Date.now().toString(16)}-${Math.random().toString(16).slice(2)}`;
}

function observeCheckoutItem(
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

export function startCheckoutBranchSwitch(args: {
  target: WorkbenchTarget;
  name: string;
  create: boolean;
  expectedHead: string | null;
  expectedSource: ExpectedSourceDto | null;
  callbacks: BranchSwitchCallbacks;
}): BranchSwitchHandle {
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

  const doneMessage = args.create
    ? `Created and switched to ${args.name}.`
    : `Switched to ${args.name}.`;

  if (args.target.kind === 'folder-view') {
    const sessionField = workbenchTargetSessionField(args.target);
    void (async () => {
      try {
        const res = await switchGitBranch(
          {
            session: sessionField,
            name: args.name,
            create: args.create,
            expectedHead: args.expectedHead
          },
          { signal: controller.signal }
        );
        if (disposed || finished) return;
        finish();
        args.callbacks.onSuccess(res.message || doneMessage, res);
      } catch (error) {
        if (disposed || finished) return;
        finish();
        args.callbacks.onError(error instanceof Error ? error.message : String(error));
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

  const sessionId = args.target.sessionId;
  const engineMachine =
    args.expectedSource?.machine ?? socketConnectionStore.localEngineMachine ?? '';

  if (!engineMachine) {
    args.callbacks.onError("This session's machine isn't known yet. Refresh and try again.");
    return { dispose() {} };
  }

  if (!args.expectedHead) {
    args.callbacks.onError(
      args.create
        ? 'Make a first commit before creating a branch.'
        : 'This branch has no commits yet, so there is nothing to switch from.'
    );
    return { dispose() {} };
  }

  const wireCommand = {
    kind: 'change_checkout',
    checkoutKind: 'branch',
    branch: args.name,
    base: null,
    folder: null,
    createBranch: args.create,
    expectedHead: args.expectedHead
  };

  function inspectRows(rows: Record<string, unknown>[] | null | undefined): void {
    if (!rows || disposed || finished) return;
    for (const row of rows) {
      const seen = observeCheckoutItem(row, sessionId, activeCommandId);
      if (seen === 'ready') {
        finish();
        args.callbacks.onSuccess(doneMessage);
        return;
      }
      if (seen !== 'waiting') {
        finish();
        args.callbacks.onError(checkoutRefusalSentence(seen.refused));
        return;
      }
    }
  }

  engineHandle = socketClient.subscribeEngine(
    { machine: engineMachine, topic: 'sessions' },
    (frame) => {
      if (disposed || finished) return;
      if (frame.type === 'snapshot') inspectRows(frame.items);
      else if (frame.type === 'events') inspectRows(frame.rows);
      else if (frame.type === 'error') {
        finish();
        args.callbacks.onError(frame.message || 'Could not observe checkout update.');
      }
    }
  );

  void (async () => {
    try {
      const entity = await socketClient.call<Record<string, unknown> | null>(
        'engine',
        'entity',
        { entityKind: 'session', entityId: sessionId, machine: engineMachine },
        { channel: 'bulk', signal: controller.signal }
      );
      if (disposed || finished) return;
      if (!entity) {
        finish();
        args.callbacks.onError("This session isn't available.");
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
      if (!receipt.applied && receipt.error === 'version_conflict' && receipt.version !== undefined) {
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
        finish();
        args.callbacks.onError(checkoutRefusalSentence(receipt.error ?? 'checkout_not_applied'));
        return;
      }
      // Check current entity once in case the transition completed before the snapshot arrived.
      const refreshed = await socketClient.call<Record<string, unknown> | null>(
        'engine',
        'entity',
        { entityKind: 'session', entityId: sessionId, machine: engineMachine },
        { channel: 'bulk', signal: controller.signal }
      );
      if (refreshed) inspectRows([refreshed]);
    } catch (error) {
      if (disposed || finished) return;
      finish();
      args.callbacks.onError(error instanceof Error ? error.message : String(error));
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

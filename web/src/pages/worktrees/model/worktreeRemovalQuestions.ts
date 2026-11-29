/**
 * worktreeRemovalQuestions.ts — confirmation dialog wording for worktree clear/remove/force actions.
 * Split from mac-command-bar's worktreeManagerRows.ts to keep every source file <= 600 lines.
 */

import { formatCommitCount, type WorktreeManagerRow } from './worktreeManagerRows';

/** The three removals this pane can start. Each asks its own question first. */
export type WorktreeRemovalKind = 'remove' | 'clear' | 'force';

export type WorktreeCapabilityState = 'unknown' | 'available' | 'unavailable';

export interface WorktreeRemovalQuestion {
  kind: WorktreeRemovalKind;
  title: string;
  intro: string;
  lines: string[];
  confirmLabel: string;
  cancelLabel: string;
  requiresTypedName: boolean;
  destructive: boolean;
}

export interface WorktreeRemovalContext {
  kind: WorktreeRemovalKind;
  pruneSingleRow: WorktreeCapabilityState;
  otherFolderGoneBranches: string[];
}

export function describeForcedRemoval(row: WorktreeManagerRow): string[] {
  const lines: string[] = [];
  if (row.worktree.isDirty) {
    lines.push('Deletes every change in this folder that was never committed.');
  }
  if (row.worktree.hasUnmergedCommits) {
    const ahead = row.aheadBehind?.ahead ?? 0;
    lines.push(
      ahead > 0
        ? `Deletes ${formatCommitCount(ahead)} on this branch that never reached a remote.`
        : 'Deletes the commits on this branch that never reached a remote.'
    );
  }
  if (row.worktree.isLocked === true) {
    const reason = (row.worktree.lockedReason ?? '').trim();
    lines.push(
      reason
        ? `Unlocks it first — it was locked because: ${reason}.`
        : 'Unlocks it first — it was locked, with no reason given.'
    );
  }
  if (row.sessions.length > 0) {
    const running = row.sessions.filter((link) => link.isRunning).length;
    const count = `${row.sessions.length} ${row.sessions.length === 1 ? 'session' : 'sessions'}`;
    lines.push(
      running > 0
        ? `${count} still point at this folder, and ${running === 1 ? 'one is' : `${running} are`} running right now.`
        : `${count} worked in this folder and will point at nothing afterwards.`
    );
  }
  if (lines.length === 0) {
    lines.push(`Deletes the folder ${row.path} and the note git keeps about it.`);
  }
  return lines;
}

function listBranches(branches: string[]): string {
  const named = branches.slice(0, 4);
  const rest = branches.length - named.length;
  const quoted = named.map((branch) => `“${branch}”`).join(', ');
  return rest > 0 ? `${quoted} and ${rest} more` : quoted;
}

function collateralClearLines(context: WorktreeRemovalContext): string[] {
  const others = context.otherFolderGoneBranches.filter((branch) => branch.trim() !== '');
  const alsoCleared =
    others.length === 0
      ? []
      : [
          `Right now that would also clear ${others.length} other ${
            others.length === 1 ? 'row' : 'rows'
          }: ${listBranches(others)}.`
        ];

  if (context.pruneSingleRow === 'available') {
    return ['Only this row is cleared. Every other row is left exactly as it is.'];
  }
  if (context.pruneSingleRow === 'unknown') {
    return [
      'The app has not answered yet whether it can clear this row on its own. If it cannot, clearing this row will also clear every other row whose folder is gone.',
      ...alsoCleared
    ];
  }
  return [
    'Because this app build is older, clearing this row will also clear every other row whose folder is gone.',
    ...alsoCleared
  ];
}

export function describeRemovalQuestion(
  row: WorktreeManagerRow,
  context: WorktreeRemovalContext
): WorktreeRemovalQuestion {
  if (context.kind === 'clear') {
    return {
      kind: 'clear',
      title: `Clear git’s record of “${row.branch}”?`,
      intro:
        'The folder is already gone. This only clears git’s records for it — nothing on disk is touched.',
      lines: [
        `Removes the note git keeps that a worktree for this branch used to be at ${row.path}.`,
        `The branch “${row.branch}” itself stays in the repository.`,
        ...collateralClearLines(context)
      ],
      confirmLabel: 'Clear this entry',
      cancelLabel: 'Leave it alone',
      requiresTypedName: false,
      destructive: false
    };
  }

  if (context.kind === 'force') {
    return {
      kind: 'force',
      title: `Delete the folder “${row.folderName}” and everything left in it?`,
      intro: `The branch “${row.branch}” stays in the repository. The folder on disk does not, and neither does anything below.`,
      lines: describeForcedRemoval(row),
      confirmLabel: 'Delete it',
      cancelLabel: 'Keep it',
      requiresTypedName: true,
      destructive: true
    };
  }

  const lines = [
    `Deletes the folder ${row.path} from your disk.`,
    'Nothing in it has been changed without being committed, and nothing is locked — the app checks again as it goes, and refuses if that has changed since this list was read.',
    `The branch “${row.branch}” stays in the repository.`
  ];
  const ahead = row.aheadBehind?.ahead ?? 0;
  if (ahead > 0) {
    lines.push(`This branch still has ${formatCommitCount(ahead)} that its remote does not have.`);
  }
  if (row.sessions.length > 0) {
    const running = row.sessions.filter((link) => link.isRunning).length;
    const count = `${row.sessions.length} ${row.sessions.length === 1 ? 'session' : 'sessions'}`;
    lines.push(
      running > 0
        ? `${count} still point at this folder, and ${running === 1 ? 'one is' : `${running} are`} running right now.`
        : `${count} worked in this folder and will point at nothing afterwards.`
    );
  }

  return {
    kind: 'remove',
    title: `Remove the worktree “${row.branch}”?`,
    intro:
      'This is the careful remove: the desktop app stops and says so if it finds anything here that was never saved anywhere else.',
    lines,
    confirmLabel: 'Remove it',
    cancelLabel: 'Keep it',
    requiresTypedName: false,
    destructive: false
  };
}

export function otherFolderGoneBranches(
  rows: WorktreeManagerRow[],
  row: WorktreeManagerRow
): string[] {
  return rows
    .filter((other) => other.folderGone && other.path !== row.path)
    .map((other) => other.branch);
}

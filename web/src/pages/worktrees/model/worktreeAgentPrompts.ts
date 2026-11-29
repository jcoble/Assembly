/**
 * worktreeAgentPrompts.ts — what the Worktrees panel's three buttons say.
 * Ported 1:1 from mac-command-bar/tauri-svelte-preview/src/lib/shell/panels/worktrees/worktreeAgentPrompts.ts.
 */
import type { WorktreeManagerRow } from './worktreeManagerRows';

/** The three things the panel can do about one worktree. */
export type WorktreeAgentActionId = 'inspect' | 'archive-and-remove' | 'remove';

/** The two that start a session. Inspect is answered by the helper instead. */
export type WorktreeSessionActionId = Exclude<WorktreeAgentActionId, 'inspect'>;

/** Everything needed to start the session one button starts. */
export interface WorktreeAgentPrompt {
  title: string;
  prompt: string;
  cwd: string;
  projectPath: string;
}

/** One button: what it says, whether it can be pressed, and why not. */
export interface WorktreeAgentAction {
  id: WorktreeAgentActionId;
  label: string;
  enabled: boolean;
  disabledReason: string | null;
  destructive: boolean;
}

const PRIMARY_CHECKOUT_REASON = "This is the repository's main checkout.";
const UNKNOWN_BLOCK_REASON = 'The app will not remove this worktree.';

const LABELS: Record<WorktreeAgentActionId, string> = {
  inspect: 'Inspect',
  'archive-and-remove': 'Archive & Remove',
  remove: 'Remove'
};

export function worktreeAgentActions(row: WorktreeManagerRow): WorktreeAgentAction[] {
  const blocked = row.isPrimary
    ? PRIMARY_CHECKOUT_REASON
    : row.canRemove
      ? null
      : row.blockedReason.trim() || UNKNOWN_BLOCK_REASON;

  return [
    {
      id: 'inspect',
      label: LABELS.inspect,
      enabled: true,
      disabledReason: null,
      destructive: false
    },
    {
      id: 'archive-and-remove',
      label: LABELS['archive-and-remove'],
      enabled: blocked === null,
      disabledReason: blocked,
      destructive: true
    },
    {
      id: 'remove',
      label: LABELS.remove,
      enabled: blocked === null,
      disabledReason: blocked,
      destructive: true
    }
  ];
}

function knownFacts(row: WorktreeManagerRow): string {
  const lines = [
    `- Branch: ${row.branch}`,
    `- Repository: ${row.repo}`,
    `- Folder: ${row.path}`,
    `- Last activity: ${row.age}`,
    `- Sessions: ${row.sessionsLabel}`
  ];
  if (row.aheadBehindLabel) lines.push(`- Remote: ${row.aheadBehindLabel}`);
  if (row.folderGone) lines.push('- The folder is no longer on disk; only the git record is left.');
  lines.push(`- Verdict so far: ${row.safety.reason}. ${row.safety.recommendation}`);
  lines.push(
    row.blockedReason
      ? `- A careful remove would be refused: ${row.blockedReason}`
      : '- A careful remove would go through.'
  );
  return lines.join('\n');
}

export function worktreeInspectFacts(row: WorktreeManagerRow): string {
  return [
    'Should this git worktree be kept or removed, and what should be done with it next?',
    '',
    `Branch: ${row.branch}`,
    `Folder: ${row.folderGone ? `${row.path} — not on disk any more` : row.path}`,
    `Remote: ${row.aheadBehindLabel || 'not read'}`,
    `Uncommitted changes: ${row.worktree.isDirty ? 'yes' : 'none'}`,
    `Last activity: ${row.age}`,
    `Sessions here: ${row.sessionsLabel}`
  ].join('\n');
}

function lookAndExplain(row: WorktreeManagerRow): string {
  return [
    '1. Inspect the worktree first. This reads it and changes nothing:',
    '',
    row.commands.audit,
    '',
    '2. Explain in plain English what is in this worktree: what the branch was for, what has',
    '   been changed, what has been committed, and whether any of it exists anywhere else.'
  ].join('\n');
}

function warnAboutRisk(): string {
  return [
    '3. Warn about anything risky before going further: uncommitted changes, commits that were',
    '   never pushed to a remote, an unmerged branch, a lock somebody set, or a session still',
    '   working in the folder. Say what you found and what would be lost.'
  ].join('\n');
}

const NO_QUIET_DELETION =
  'Do not delete anything you found risky without saying so first and saying exactly what would\n' +
  'be lost. If you are unsure whether work here exists anywhere else, stop and say so instead of\n' +
  'removing it.';

function removalPrompt(row: WorktreeManagerRow, archiveFirst: boolean): string {
  const steps = [lookAndExplain(row), warnAboutRisk(), NO_QUIET_DELETION, ''];
  let step = 4;

  if (archiveFirst) {
    steps.push(
      `${step}. Copy the work somewhere safe before anything is removed:`,
      '',
      row.commands.backup,
      ''
    );
    step += 1;
  }

  steps.push(
    `${step}. Only once steps 2 and 3 have been said out loud, remove the worktree:`,
    '',
    row.commands.cleanup,
    '',
    '   Git refuses this while there is work in the folder it cannot account for. That refusal is',
    '   the point: do not force past it until you have said what would be lost and confirmed a',
    '   copy of it exists somewhere else.',
    ''
  );
  step += 1;

  steps.push(
    `${step}. Report exactly what you did, what was removed, and where anything you saved went.`,
    '   If you decided not to remove it, say that and say why.'
  );

  const opening = archiveFirst
    ? `Archive and then remove the git worktree at ${row.path} on branch ${row.branch} — but only after`
    : `Remove the git worktree at ${row.path} on branch ${row.branch} — but only after`;

  return [
    `${opening} you have looked at it and explained what is there.`,
    '',
    'What this list believes about it, for you to confirm rather than trust:',
    knownFacts(row),
    '',
    ...steps
  ].join('\n');
}

export interface WorktreeAgentQuestion {
  title: string;
  intro: string;
  lines: string[];
  confirmLabel: string;
  cancelLabel: string;
  requiresTypedName: boolean;
  destructive: boolean;
}

function riskLines(row: WorktreeManagerRow): string[] {
  const lines: string[] = [];
  if (row.worktree.isDirty) lines.push('This folder has changes that were never committed.');
  if (row.worktree.hasUnmergedCommits) {
    lines.push('This branch has commits that never reached a remote.');
  }
  if (row.worktree.isLocked === true) lines.push('Somebody locked this worktree.');
  if (row.sessions.length > 0) {
    const running = row.sessions.filter((link) => link.isRunning).length;
    lines.push(
      running > 0
        ? `${row.sessionsLabel}, so removing the folder would interrupt work in progress.`
        : `${row.sessionsLabel}, and those sessions would point at nothing afterwards.`
    );
  }
  return lines;
}

export function describeWorktreeAgentQuestion(
  action: WorktreeSessionActionId,
  row: WorktreeManagerRow
): WorktreeAgentQuestion {
  const archiveFirst = action === 'archive-and-remove';

  const lines = [
    `Starts a session in ${row.path}, which appears in the sessions list like any other.`,
    'It reads the worktree first and says in plain English what it found.',
    'It warns about anything risky before it removes anything, and stops rather than deleting work it cannot account for.'
  ];
  if (archiveFirst) lines.push('It copies the work somewhere safe before removing the folder.');
  lines.push(...riskLines(row));
  lines.push(`The branch “${row.branch}” stays in the repository either way.`);

  return {
    title: archiveFirst
      ? `Start a session to archive and remove “${row.folderName}”?`
      : `Start a session to remove “${row.folderName}”?`,
    intro:
      'Nothing is removed by pressing this. A session starts, looks at the folder, and reports before it acts — you can read what it says and stop it.',
    lines,
    confirmLabel: 'Start it',
    cancelLabel: 'Leave it alone',
    requiresTypedName: false,
    destructive: true
  };
}

export function worktreeAgentPrompt(
  action: WorktreeSessionActionId,
  row: WorktreeManagerRow,
  primaryPath: string | null
): WorktreeAgentPrompt {
  const titles: Record<WorktreeSessionActionId, string> = {
    'archive-and-remove': `Archive and remove ${row.folderName}`,
    remove: `Remove ${row.folderName}`
  };

  return {
    title: titles[action],
    prompt: removalPrompt(row, action === 'archive-and-remove'),
    cwd: row.path,
    projectPath: (primaryPath ?? '').trim() || row.path
  };
}

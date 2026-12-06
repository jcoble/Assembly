export interface DiscardTarget {
  relativePath: string;
  untracked: boolean;
}

export interface DiscardRequest {
  scope: 'file' | 'all';
  targets: DiscardTarget[];
  untrackedCount?: number;
}

export interface DiscardQuestion {
  title: string;
  intro: string;
  lines: string[];
  confirmLabel: string;
  cancelLabel: string;
  destructive: true;
  deletesFiles: boolean;
}

export const DISCARD_NAMES_SHOWN = 5;

export interface DiscardGuardInput {
  visible: boolean;
  canChange: boolean;
  busy: boolean;
}

/** Discard confirmation prompts may only open while Source Control is actively visible. */
export function canRequestDiscard(input: DiscardGuardInput): boolean {
  return input.visible && input.canChange && !input.busy;
}

/** Clears any pending discard confirmation whenever Source Control becomes hidden or covered. */
export function reconcilePendingDiscard<T>(pending: T | null, visible: boolean): T | null {
  return visible ? pending : null;
}

function count(value: number, singular: string): string {
  return value === 1 ? `1 ${singular}` : `${value} ${singular}s`;
}

export function describeDiscardTargets(targets: DiscardTarget[]): string[] {
  const shown = targets.slice(0, DISCARD_NAMES_SHOWN).map((target) => target.relativePath);
  const hidden = targets.length - shown.length;
  if (hidden > 0) shown.push(`…and ${count(hidden, 'more file')}`);
  return shown;
}

export function describeDiscardQuestion(request: DiscardRequest): DiscardQuestion {
  const untracked = request.targets.filter((target) => target.untracked);

  if (request.scope === 'all') {
    const untrackedCount = request.untrackedCount ?? untracked.length;
    const lines = [
      'Every tracked file goes back to how the last commit has it, staged or not.'
    ];
    if (untrackedCount > 0) {
      lines.push(
        `${count(untrackedCount, 'new file')} git has never tracked will be deleted from disk.`
      );
    }
    lines.push('Git keeps no copy of this. It cannot be undone.');
    return {
      title: 'Discard every change?',
      intro: 'This throws away the whole working copy, not just what is on screen.',
      lines,
      confirmLabel: untrackedCount > 0 ? 'Discard and delete' : 'Discard everything',
      cancelLabel: 'Keep my changes',
      destructive: true,
      deletesFiles: untrackedCount > 0
    };
  }

  const one = request.targets.length === 1;
  const lines: string[] = [];
  if (untracked.length > 0) {
    lines.push(
      `${count(untracked.length, 'file')} git has never tracked will be deleted from disk.`
    );
  }
  const tracked = request.targets.length - untracked.length;
  if (tracked > 0) {
    lines.push(
      `${count(tracked, 'file')} goes back to how the last commit has it, staged or not.`
    );
  }
  lines.push(...describeDiscardTargets(request.targets));
  lines.push('Git keeps no copy of this. It cannot be undone.');

  return {
    title: one
      ? 'Discard changes to this file?'
      : `Discard changes to ${count(request.targets.length, 'file')}?`,
    intro: 'The work in it is not committed anywhere, so it goes for good.',
    lines,
    confirmLabel: untracked.length > 0 && tracked === 0 ? 'Delete the file' : 'Discard changes',
    cancelLabel: 'Keep my changes',
    destructive: true,
    deletesFiles: untracked.length > 0
  };
}

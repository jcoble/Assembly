import type { GitWorkingStatus } from '@/entities/git-repository';

export type SourceControlRemoteActionId = 'fetch' | 'pull' | 'push';

export interface SourceControlRemoteAction {
  id: SourceControlRemoteActionId;
  label: string;
  enabled: boolean;
  disabledReason: string | null;
}

export interface SourceControlRemoteContext {
  canWrite: boolean;
  readOnlyReason: string;
  busy: boolean;
  remotes: string[] | null;
}

const NO_REPOSITORY = 'This panel is not pointed at a repository folder yet.';
const NO_UPSTREAM =
  'This branch has no upstream branch, so there is no matching remote branch to pull from or push to.';
const STILL_RUNNING = 'Wait for the current source-control action to finish.';

export function sourceControlRemoteActions(
  status: GitWorkingStatus | null,
  root: string,
  context: SourceControlRemoteContext
): SourceControlRemoteAction[] {
  const commonReason =
    root.trim() === ''
      ? NO_REPOSITORY
      : !context.canWrite
        ? context.readOnlyReason
        : context.busy
          ? STILL_RUNNING
          : null;

  return (
    [
      ['fetch', 'Fetch'],
      ['pull', 'Pull'],
      ['push', 'Push']
    ] as const
  ).map(([id, label]) => {
    const reason =
      commonReason ??
      (status?.hasUpstream
        ? null
        : id !== 'fetch'
          ? NO_UPSTREAM
          : context.remotes === null
            ? 'Reading this repository’s remotes…'
            : context.remotes.length === 0
              ? 'This repository has no remote. Add one to fetch.'
              : null);
    return { id, label, enabled: reason === null, disabledReason: reason };
  });
}

export function sourceControlPublishAction(
  status: GitWorkingStatus | null,
  root: string,
  context: SourceControlRemoteContext
): Omit<SourceControlRemoteAction, 'id'> {
  const disabledReason =
    root.trim() === ''
      ? NO_REPOSITORY
      : !context.canWrite
        ? context.readOnlyReason
        : context.busy
          ? STILL_RUNNING
          : !status?.branch || status.branch === 'HEAD'
            ? 'Choose a branch before publishing.'
            : status.hasUpstream
              ? 'This branch already has an upstream. Use Push.'
              : null;
  return { label: 'Publish branch…', enabled: disabledReason === null, disabledReason };
}

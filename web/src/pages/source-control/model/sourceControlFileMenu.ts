import {
  hasGitFileUnstagedChanges,
  isGitFileDeleted,
  isGitFileStaged,
  type GitWorkingFile
} from '@/entities/git-repository';

export type SourceControlFileActionId =
  | 'view'
  | 'stage'
  | 'unstage'
  | 'discard'
  | 'copy-path'
  | 'copy-relative-path'
  | 'open-in-editor'
  | 'reveal-in-finder';

export interface SourceControlFileAction {
  id: SourceControlFileActionId;
  label: string;
  enabled: boolean;
  disabledReason: string | null;
}

const NO_REPOSITORY = 'This panel is not pointed at a repository folder yet.';
const FILE_IS_GONE = 'This file was deleted, so there is nothing on disk to open.';
const NOTHING_TO_STAGE = 'Everything in this file is already staged.';
const NOTHING_TO_UNSTAGE = 'Nothing about this file is staged.';

function action(
  id: SourceControlFileActionId,
  label: string,
  reason: string | null
): SourceControlFileAction {
  return { id, label, enabled: reason === null, disabledReason: reason };
}

export interface SourceControlFileActionContext {
  canWrite: boolean;
  readOnlyReason: string;
  busy: boolean;
  canOpenInEditor?: boolean;
  isRemote?: boolean;
}

export function sourceControlFileActions(
  file: GitWorkingFile,
  root: string,
  context: SourceControlFileActionContext
): SourceControlFileAction[] {
  const noRoot = root.trim() === '' ? NO_REPOSITORY : null;
  const gone = isGitFileDeleted(file) ? FILE_IS_GONE : null;
  const cannotWrite = context.canWrite
    ? context.busy
      ? 'Wait for the current source-control action to finish.'
      : null
    : context.readOnlyReason;
  const write = noRoot ?? cannotWrite;
  const cannotOpenInEditor = context.canOpenInEditor === false ? context.readOnlyReason : null;
  const remoteRevealReason = context.isRemote
    ? 'Files on a remote machine cannot be revealed in local Finder.'
    : null;

  return [
    action('view', 'View changes', noRoot ?? gone),
    action(
      'stage',
      'Stage this file',
      write ?? (hasGitFileUnstagedChanges(file) ? null : NOTHING_TO_STAGE)
    ),
    action(
      'unstage',
      'Unstage this file',
      write ?? (isGitFileStaged(file) ? null : NOTHING_TO_UNSTAGE)
    ),
    action('discard', 'Discard changes…', write),
    action('copy-path', 'Copy path', noRoot),
    action('copy-relative-path', 'Copy relative path', null),
    action('open-in-editor', 'Open in editor', noRoot ?? gone ?? cannotOpenInEditor),
    action('reveal-in-finder', 'Reveal in Finder', noRoot ?? gone ?? remoteRevealReason)
  ];
}

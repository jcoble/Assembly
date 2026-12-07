/**
 * What a session card in the History panel offers, and what it cannot.
 *
 * Pure module: decides which actions a given session supports and writes the plain-English
 * disabled reason for unsupported ones. Zero provider-name branching — resume commands come
 * directly from the backend (`RailEntry.resumeCommand` or scanner command).
 */
import type { ProviderConversationImportRequest } from '../api/sessionHistorySocket.ts';
import type { SessionLibraryRecord } from './sessionLibraryModel.ts';
import { hasTranscriptReader, runningRuntimeStates } from './sessionHistoryViewModel.ts';

export type SessionHistoryActionId =
  | 'resume-assembly'
  | 'view-log'
  | 'copy-resume-command'
  | 'open-log'
  | 'reveal-log'
  | 'open-working-directory'
  | 'copy-session-id'
  | 'copy-log-path'
  | 'delete';

export interface SessionHistoryAction {
  id: SessionHistoryActionId;
  label: string;
  enabled: boolean;
  /** Plain English, shown as the item's tooltip when it is off. Null when enabled. */
  disabledReason: string | null;
  destructive: boolean;
}

/** The order a person sees, in the menu and in the expanded action row. */
export const SESSION_HISTORY_ACTION_IDS: readonly SessionHistoryActionId[] = [
  'resume-assembly',
  'view-log',
  'copy-resume-command',
  'open-log',
  'reveal-log',
  'open-working-directory',
  'copy-session-id',
  'copy-log-path',
  'delete'
];

const NO_TRANSCRIPT = 'No transcript file was found for this session.';
const NO_FOLDER = 'This session has no folder recorded.';
const NO_RESUME_COMMAND = 'This session has no resume command to copy.';
const NOT_OURS = 'Only sessions started in this app can be deleted.';
const NO_SESSION_ID = 'This session has no provider session id to read a transcript for.';
const UNREADABLE_AGENT = 'This app cannot read transcripts written by this agent.';

/** Backend-supplied resume command for this session, or null when none was reported. */
export function sessionResumeCommand(record: SessionLibraryRecord): string | null {
  const fromOwned = record.resumeCommand?.trim();
  if (fromOwned) return fromOwned;
  const fromScanner = record.available?.resumeCommands?.[0]?.trim();
  return fromScanner || null;
}

/** What Copy Session ID puts on the clipboard: provider ID when present, else row identity. */
export function sessionHistoryIdentity(record: SessionLibraryRecord): string {
  return record.nativeSessionId ?? record.ownedId ?? record.key;
}

/**
 * What Resume as Assembly Session asks the backend for when importing an external provider
 * transcript. Null when any required field is missing or the session is currently running here.
 */
export function sessionTranscriptImport(
  record: SessionLibraryRecord
): ProviderConversationImportRequest | null {
  const provider = hasTranscriptReader(record.provider) ? record.provider.trim() : '';
  const nativeSessionId = record.nativeSessionId?.trim() ?? '';
  const transcriptPath = record.logPath?.trim() ?? '';
  const cwd = record.canonicalCwd?.trim() ?? '';
  if (!provider || !nativeSessionId || !transcriptPath || !cwd) return null;
  if (record.ownedId && record.runtimeState && runningRuntimeStates.has(record.runtimeState)) {
    return null;
  }
  const title = record.title?.trim() || null;
  return {
    provider,
    nativeSessionId,
    transcriptPath,
    cwd,
    title,
    machine: record.machine
  };
}

function action(
  id: SessionHistoryActionId,
  label: string,
  available: boolean,
  reason: string,
  destructive = false
): SessionHistoryAction {
  return {
    id,
    label,
    enabled: available,
    disabledReason: available ? null : reason,
    destructive
  };
}

export function sessionHistoryActions(
  record: SessionLibraryRecord,
  machineScanning = false,
  runningElsewhere = false
): SessionHistoryAction[] {
  const hasLog = Boolean(record.logPath?.trim());
  const hasFolder = Boolean(record.canonicalCwd?.trim());
  const canResumeAssembly = sessionTranscriptImport(record) !== null;
  const resumeLabel = record.ownedId ? 'Resume here' : 'Resume in Assembly';
  const waiting = (machineScanning && Boolean(record.ownedId)) || runningElsewhere;
  const resumeReason = runningElsewhere
    ? 'Running outside Assembly'
    : waiting
      ? 'Scanning…'
      : !record.nativeSessionId?.trim()
        ? NO_SESSION_ID
        : !hasLog
          ? NO_TRANSCRIPT
          : !hasFolder
            ? NO_FOLDER
            : UNREADABLE_AGENT;

  const actions = [
    action(
      'resume-assembly',
      resumeLabel,
      !waiting && (Boolean(record.ownedId) || canResumeAssembly),
      resumeReason
    ),
    action('view-log', 'View Log', hasLog, NO_TRANSCRIPT),
    action(
      'copy-resume-command',
      'Copy Resume Command',
      Boolean(sessionResumeCommand(record)),
      NO_RESUME_COMMAND
    ),
    action('open-log', 'Open Log', hasLog, NO_TRANSCRIPT),
    action('reveal-log', 'Reveal Log', hasLog, NO_TRANSCRIPT),
    action('open-working-directory', 'Open Working Directory', hasFolder, NO_FOLDER),
    action('copy-session-id', 'Copy Session ID', true, ''),
    action('copy-log-path', 'Copy Log Path', hasLog, NO_TRANSCRIPT),
    action('delete', 'Delete', Boolean(record.ownedId), NOT_OURS, true)
  ];
  return record.machine !== 'local'
    ? actions.filter((entry) =>
        ['resume-assembly', 'copy-resume-command', 'copy-session-id', 'delete'].includes(entry.id)
      )
    : actions;
}

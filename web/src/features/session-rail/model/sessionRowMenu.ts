/**
 * 1:1 right-click menu roster for a session rail row (ported from mac-command-bar/sessionRowMenu.ts).
 * Items that cannot run yet stay visible and disabled with a plain tooltip so the menu never jumps shape.
 */

import type { RailEntry, SessionMarkState } from './sessionRailView';
import { markStateOf } from './sessionRailListItems';

export type SessionRowMenuAction =
  | 'rename'
  | 'move-to-project'
  | 'pin'
  | 'unpin'
  | 'mark-orchestrator'
  | 'unmark-orchestrator'
  | 'mark-done'
  | 'reopen'
  | 'archive'
  | 'unsettle'
  | 'copy-deeplink'
  | 'copy-session-id'
  | 'copy-resume-command'
  | 'copy-worktree-path'
  | 'continue-in-new-session'
  | 'open-in-editor'
  | 'open-source-control'
  | 'reveal-in-finder'
  | 'delete';

export interface SessionRowMenuItem {
  id: SessionRowMenuAction;
  label: string;
  enabled: boolean;
  disabledReason?: string;
  hint?: string;
  destructive?: boolean;
  startsGroup?: boolean;
}

const NO_BACKEND = 'Not available yet';

export function buildSessionRowMenuItems(entry: RailEntry): SessionRowMenuItem[] {
  const status: SessionMarkState = markStateOf(entry);
  const pinned = entry.pinnedAt !== null && entry.pinnedAt !== undefined;
  const orchestrator = entry.orchestratorAt !== null && entry.orchestratorAt !== undefined;
  const topLevel = entry.depth === 0 && !entry.parentSessionId;
  const resumeCommand = entry.resumeCommand?.trim() || null;
  const worktreePath = entry.worktree?.trim() || null;

  const items: SessionRowMenuItem[] = [
    { id: 'rename', label: 'Rename', enabled: true },
    { id: 'move-to-project', label: 'Move to project…', enabled: true },
    pinned
      ? { id: 'unpin', label: 'Unpin', enabled: true }
      : { id: 'pin', label: 'Pin to top', enabled: true },
    orchestrator
      ? { id: 'unmark-orchestrator', label: 'Unmark main orchestrator', enabled: true }
      : topLevel
        ? {
            id: 'mark-orchestrator',
            label: 'Make main orchestrator',
            enabled: true,
            hint: 'The session you mostly talk to; it can reach every other top-level session'
          }
        : {
            id: 'mark-orchestrator',
            label: 'Make main orchestrator',
            enabled: false,
            disabledReason: 'Only a top-level session can be the main orchestrator'
          }
  ];

  if (status === 'working') {
    items.push({ id: 'mark-done', label: 'Mark done', enabled: true });
  }
  if (status === 'done') {
    items.push({ id: 'reopen', label: 'Move back to Working', enabled: true });
  }
  if (status === 'settled') {
    items.push({ id: 'unsettle', label: 'Move back to Done', enabled: true });
  } else {
    items.push({ id: 'archive', label: 'Archive (Settle)', enabled: true });
  }

  items.push(
    {
      id: 'copy-deeplink',
      label: 'Copy deeplink',
      enabled: true,
      hint: 'An assembly:// link that opens this session from anywhere',
      startsGroup: true
    },
    {
      id: 'copy-session-id',
      label: 'Copy session id',
      enabled: Boolean(entry.sessionId),
      disabledReason: entry.sessionId ? undefined : 'This session has no id recorded',
      hint: entry.sessionId || undefined
    },
    {
      id: 'copy-resume-command',
      label: 'Copy resume command',
      enabled: Boolean(resumeCommand || entry.sessionId),
      disabledReason: resumeCommand || entry.sessionId ? undefined : 'This session has no resume command',
      hint: resumeCommand
        ? `${resumeCommand}\nDo not keep the session open in the app and the CLI at the same time; both would write to it.`
        : 'Copy the provider CLI resume command for this session'
    },
    {
      id: 'copy-worktree-path',
      label: 'Copy worktree path',
      enabled: Boolean(worktreePath),
      disabledReason: worktreePath ? undefined : 'This session has no worktree recorded'
    },
    {
      id: 'continue-in-new-session',
      label: 'Continue in new session',
      enabled: false,
      disabledReason: NO_BACKEND
    },
    { id: 'open-in-editor', label: 'Open in editor', enabled: true, startsGroup: true },
    { id: 'open-source-control', label: 'Open source control', enabled: true },
    {
      id: 'reveal-in-finder',
      label: 'Reveal in Finder',
      enabled: false,
      disabledReason: NO_BACKEND
    },
    { id: 'delete', label: 'Delete', enabled: true, destructive: true, startsGroup: true }
  );

  return items;
}

import type { WorkbenchTarget } from './workbenchTarget';

export type RightCoreTabId = 'file-explorer' | 'source-control' | 'agents' | 'notion-tasks';
export type RightOverflowTabId =
  | 'worktrees'
  | 'terminal'
  | 'project-actions'
  | 'session-context'
  | 'session-history';
export type RightPanelTabId = RightCoreTabId | RightOverflowTabId;

export const RIGHT_CORE_TABS: readonly RightCoreTabId[] = [
  'file-explorer',
  'source-control',
  'agents',
  'notion-tasks'
] as const;

export const RIGHT_OVERFLOW_TABS: readonly RightOverflowTabId[] = [
  'worktrees',
  'terminal',
  'project-actions',
  'session-context',
  'session-history'
] as const;

export type SecondaryTabKind =
  | 'web-browser'
  | 'git-changes'
  | 'git-history'
  | 'pull-requests'
  | 'code-editor';

export type FullFrameScreenId =
  | 'projects'
  | 'workflows'
  | 'build-board'
  | 'agent-mail'
  | 'settings';

export type UtilityPopoverId = 'resource-manager' | 'usage';
export type BottomDockId = 'problems' | 'assistance';

export interface SecondaryTabPayload {
  target?: WorkbenchTarget | null;
  path?: string;
  line?: number;
  scope?: string;
  number?: number;
  repo?: string;
  url?: string;
}

export interface SecondaryTab {
  id: string;
  kind: SecondaryTabKind;
  title: string;
  payload?: SecondaryTabPayload;
}

export interface SessionJumpRequest {
  seq: number;
  id: string;
  machine?: string | null;
  title?: string | null;
}

export interface NotionTaskOpenRequest {
  seq: number;
  taskId?: string | null;
  url?: string | null;
}

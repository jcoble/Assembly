/**
 * worktreeManagerRows.ts — pure row join for the Worktrees panel.
 * Ported 1:1 from mac-command-bar/tauri-svelte-preview/src/lib/shell/worktrees/worktreeManagerRows.ts
 * (removal question builders split into worktreeRemovalQuestions.ts to stay <= 600 lines).
 */

import { formatLastActivity } from '@/shared/lib';
import type { ProjectWorktree, WorktreeRepositorySummary } from './worktreeRecord';
import {
  buildWorktreeSafetySummary,
  worktreeDecisionLane,
  type WorktreeDecisionLane,
  type WorktreeSafetySummary
} from './worktreeSafety';

/** A session as this pane needs to see one: where it works and whether it runs. */
export interface WorktreeSessionInput {
  ownedId: string;
  title: string;
  cwd: string;
  projectPath: string | null;
  state: 'live' | 'background' | 'exited';
}

/** One session that has worked in a worktree. */
export interface WorktreeSessionLink {
  ownedId: string;
  title: string;
  isRunning: boolean;
}

/** How loudly a chip should read. */
export type WorktreeChipTone = 'danger' | 'warn' | 'info';

/** One short word on a row, saying something that would stop a removal. */
export interface WorktreeChip {
  id: 'dirty' | 'unmerged' | 'locked' | 'prunable';
  label: string;
  short: string;
  title: string;
  tone: WorktreeChipTone;
}

/** How this branch stands against its remote. `null` means we did not read it. */
export interface WorktreeAheadBehind {
  ahead: number;
  behind: number;
  hasUpstream: boolean;
}

/** One labelled fact in an open row's detail block. */
export interface WorktreeFact {
  label: string;
  value: string;
  stamp: string;
}

/** One row of the pane: a worktree with everything known about it attached. */
export interface WorktreeManagerRow {
  worktree: ProjectWorktree;
  path: string;
  repo: string;
  branch: string;
  folderName: string;
  taskId: string | null;
  isPrimary: boolean;
  folderGone: boolean;
  age: string;
  lastActivity: string | null;
  chips: WorktreeChip[];
  aheadBehind: WorktreeAheadBehind | null;
  aheadBehindLabel: string;
  sessions: WorktreeSessionLink[];
  sessionsLabel: string;
  safety: WorktreeSafetySummary;
  lane: WorktreeDecisionLane;
  commands: { audit: string; backup: string; cleanup: string };
  canRemove: boolean;
  blockedReason: string;
}

/** What the pane joins together to build its rows. */
export interface WorktreeManagerInput {
  worktrees: ProjectWorktree[];
  repositories: WorktreeRepositorySummary[];
  sessions: WorktreeSessionInput[];
  primaryPath: string | null;
  now?: number | Date;
}

export function normalizeWorktreePath(value: string | null | undefined): string {
  const trimmed = (value ?? '').trim();
  if (trimmed === '') return '';
  if (trimmed === '/') return '/';
  return trimmed.replace(/\/+$/, '');
}

export function worktreeFolderName(path: string | null | undefined): string {
  const parts = normalizeWorktreePath(path).split('/').filter(Boolean);
  return parts.length > 0 ? parts[parts.length - 1] : '';
}

export function primaryCheckoutPath(
  worktrees: ProjectWorktree[],
  fallbackRoot: string | null | undefined
): string {
  const explicit = worktrees.find((entry) => entry.isMain);
  if (explicit) return normalizeWorktreePath(explicit.path);
  const first = worktrees[0];
  if (first) return normalizeWorktreePath(first.path);
  return normalizeWorktreePath(fallbackRoot);
}

export function findAheadBehind(
  worktree: ProjectWorktree,
  repositories: WorktreeRepositorySummary[]
): WorktreeAheadBehind | null {
  const wanted = normalizeWorktreePath(worktree.path);
  if (!wanted) return null;
  const match = repositories.find(
    (summary) => normalizeWorktreePath(summary.path) === wanted && !summary.error
  );
  if (!match) return null;
  return {
    ahead: match.ahead ?? 0,
    behind: match.behind ?? 0,
    hasUpstream: Boolean(match.hasUpstream)
  };
}

export function formatCommitCount(count: number): string {
  return `${count} ${count === 1 ? 'commit' : 'commits'}`;
}

export function describeAheadBehind(counts: WorktreeAheadBehind | null): string {
  if (!counts) return '';
  if (!counts.hasUpstream) return 'This branch is not on any remote';
  const parts: string[] = [];
  if (counts.ahead > 0) parts.push(`${formatCommitCount(counts.ahead)} to push`);
  if (counts.behind > 0) parts.push(`${formatCommitCount(counts.behind)} to pull`);
  return parts.length === 0 ? 'Up to date with its remote' : parts.join(', ');
}

function sessionFolder(session: WorktreeSessionInput): string {
  return normalizeWorktreePath(session.cwd) || normalizeWorktreePath(session.projectPath);
}

export function sessionsForWorktree(
  worktree: ProjectWorktree,
  sessions: WorktreeSessionInput[]
): WorktreeSessionLink[] {
  const wanted = normalizeWorktreePath(worktree.path);
  if (!wanted) return [];
  const seen = new Set<string>();
  const links: WorktreeSessionLink[] = [];
  for (const session of sessions) {
    if (sessionFolder(session) !== wanted) continue;
    if (seen.has(session.ownedId)) continue;
    seen.add(session.ownedId);
    links.push({
      ownedId: session.ownedId,
      title: session.title,
      isRunning: session.state === 'live'
    });
  }
  return links;
}

export function describeSessions(links: WorktreeSessionLink[]): string {
  if (links.length === 0) return 'No session has worked here';
  const running = links.filter((link) => link.isRunning).length;
  const head = `${links.length} ${links.length === 1 ? 'session' : 'sessions'} worked here`;
  if (running === 0) return head;
  if (running === links.length && running > 1) return `${head}, both still running`;
  return `${head}, ${running} still running`;
}

export function describeWorktreeAge(
  lastActivity: string | null | undefined,
  now: number | Date
): string {
  const when = now instanceof Date ? now : new Date(now);
  return formatLastActivity(lastActivity, when) || 'no activity recorded';
}

function isPrunable(worktree: ProjectWorktree): boolean {
  return worktree.isPrunable === true;
}

function isLocked(worktree: ProjectWorktree): boolean {
  return worktree.isLocked === true;
}

export function worktreeChips(worktree: ProjectWorktree): WorktreeChip[] {
  const chips: WorktreeChip[] = [];
  if (worktree.isDirty) {
    chips.push({
      id: 'dirty',
      label: 'Uncommitted changes',
      short: 'Uncommitted',
      title: 'Files here have been changed and never committed.',
      tone: 'warn'
    });
  }
  if (worktree.hasUnmergedCommits) {
    chips.push({
      id: 'unmerged',
      label: 'Commits not pushed',
      short: 'Not pushed',
      title: 'This branch has commits that are on no remote.',
      tone: 'warn'
    });
  }
  if (isLocked(worktree)) {
    const reason = (worktree.lockedReason ?? '').trim();
    chips.push({
      id: 'locked',
      label: 'Locked',
      short: 'Locked',
      title: reason
        ? `Someone locked this worktree because: ${reason}.`
        : 'Someone locked this worktree, with no reason given.',
      tone: 'danger'
    });
  }
  if (isPrunable(worktree)) {
    const reason = (worktree.prunableReason ?? '').trim();
    chips.push({
      id: 'prunable',
      label: 'Folder is gone',
      short: 'Folder gone',
      title: reason
        ? `The folder is no longer on disk: ${reason}. Only git's note about it is left.`
        : "The folder is no longer on disk. Only git's note about it is left.",
      tone: 'info'
    });
  }
  return chips;
}

export function safeRemoveBlockedReason(worktree: ProjectWorktree): string {
  if (isPrunable(worktree)) return '';
  const reasons: string[] = [];
  if (worktree.isDirty) reasons.push('It has changes that were never committed.');
  if (worktree.hasUnmergedCommits) {
    reasons.push('It has commits that were never pushed to a remote.');
  }
  if (isLocked(worktree)) reasons.push('It is locked.');
  return reasons.join(' ');
}

function activityRank(lastActivity: string | null): number {
  if (!lastActivity) return Number.NEGATIVE_INFINITY;
  const parsed = Date.parse(lastActivity);
  return Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed;
}

export function buildWorktreeManagerRows(input: WorktreeManagerInput): WorktreeManagerRow[] {
  const now = input.now ?? Date.now();
  const primaryPath = primaryCheckoutPath(input.worktrees, input.primaryPath);
  const activeSessionPaths = input.sessions
    .filter((session) => session.state === 'live')
    .map(sessionFolder);

  const rows = input.worktrees.map((worktree): WorktreeManagerRow => {
    const path = normalizeWorktreePath(worktree.path);
    const safety = buildWorktreeSafetySummary(worktree, {
      primaryPath,
      activeSessionPaths,
      now
    });
    const aheadBehind = findAheadBehind(worktree, input.repositories);
    const sessions = sessionsForWorktree(worktree, input.sessions);
    const isPrimary = worktree.isMain === true || (path !== '' && path === primaryPath);
    const blockedReason = safeRemoveBlockedReason(worktree);
    const taskId = (worktree.taskID ?? '').trim();

    return {
      worktree,
      path,
      repo: worktree.repo,
      branch: worktree.branch,
      folderName: worktreeFolderName(worktree.path),
      taskId: taskId === '' ? null : taskId,
      isPrimary,
      folderGone: !isPrimary && isPrunable(worktree),
      age: describeWorktreeAge(worktree.lastActivity, now),
      lastActivity: worktree.lastActivity,
      chips: worktreeChips(worktree),
      aheadBehind,
      aheadBehindLabel: describeAheadBehind(aheadBehind),
      sessions,
      sessionsLabel: describeSessions(sessions),
      safety,
      lane: worktreeDecisionLane(safety),
      commands: {
        audit: safety.auditCommand,
        backup: safety.backupCommand,
        cleanup: safety.cleanupCommand
      },
      canRemove: !isPrimary && blockedReason === '',
      blockedReason
    };
  });

  return rows.sort((left, right) => {
    if (left.isPrimary !== right.isPrimary) return left.isPrimary ? -1 : 1;
    const byActivity = activityRank(right.lastActivity) - activityRank(left.lastActivity);
    if (byActivity !== 0 && Number.isFinite(byActivity)) return byActivity;
    if (activityRank(left.lastActivity) !== activityRank(right.lastActivity)) {
      return activityRank(left.lastActivity) === Number.NEGATIVE_INFINITY ? 1 : -1;
    }
    return left.branch.localeCompare(right.branch);
  });
}

export function summarizeWorktreeManager(rows: WorktreeManagerRow[]): string {
  if (rows.length === 0) return 'No worktrees';
  const primary = rows.filter((row) => row.isPrimary).length;
  const safe = rows.filter((row) => !row.isPrimary && row.canRemove).length;
  const deciding = rows.length - primary - safe;
  const parts: string[] = [];
  if (primary > 0) parts.push(`${primary} main checkout`);
  if (safe > 0) parts.push(`${safe} safe to remove`);
  if (deciding > 0) parts.push(`${deciding} need${deciding === 1 ? 's' : ''} a decision`);
  const head = `${rows.length} ${rows.length === 1 ? 'worktree' : 'worktrees'}`;
  return parts.length === 0 ? head : `${head}: ${parts.join(', ')}`;
}

export function worktreeFacts(row: WorktreeManagerRow): WorktreeFact[] {
  const facts: WorktreeFact[] = [];
  if (row.path) {
    facts.push({
      label: 'Folder',
      value: row.folderGone ? `${row.path} — not on disk any more` : row.path,
      stamp: ''
    });
  }
  facts.push({ label: 'Last activity', value: row.age, stamp: row.lastActivity ?? '' });
  if (row.aheadBehindLabel) {
    facts.push({ label: 'Remote', value: row.aheadBehindLabel, stamp: '' });
  }
  facts.push({ label: 'Sessions', value: row.sessionsLabel, stamp: '' });
  return facts;
}

export function filterWorktreeRows(
  rows: WorktreeManagerRow[],
  query: string
): WorktreeManagerRow[] {
  const needle = (query ?? '').trim().toLowerCase();
  if (needle === '') return rows;
  return rows.filter((row) =>
    [row.branch, row.taskId ?? '', row.folderName, row.path, row.repo]
      .join(' ')
      .toLowerCase()
      .includes(needle)
  );
}

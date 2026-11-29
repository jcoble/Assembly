/**
 * worktreeSafety.ts — safety verdict, decision lane, checklist, and audit/backup/cleanup commands.
 * Ported 1:1 from mac-command-bar/tauri-svelte-preview/src/lib/worktreeSafety.ts.
 */

import type { ProjectWorktree } from './worktreeRecord';

export type WorktreeSafetyKind = 'protected' | 'blocked' | 'ready' | 'review';
export type WorktreeAgeBucket = 'active' | 'stale' | 'unknown';

export type WorktreeSafetySummary = {
  kind: WorktreeSafetyKind;
  ageBucket: WorktreeAgeBucket;
  activeSessionCount: number;
  savedWorkspaceCount: number;
  badge: string;
  reason: string;
  recommendation: string;
  activityLabel: string;
  auditCommand: string;
  backupCommand: string;
  cleanupCommand: string;
  decisionChecklist: string[];
};

export type WorktreeDecisionLaneTone = 'blocked' | 'backup' | 'cleanup' | 'review' | 'protected';

export type WorktreeDecisionLane = {
  label: string;
  detail: string;
  tone: WorktreeDecisionLaneTone;
};

export type WorktreeSafetyOptions = {
  primaryPath?: string | null;
  activeSessionPaths?: Array<string | null | undefined>;
  savedWorkspacePaths?: Array<string | null | undefined>;
  now?: number | Date;
  staleAfterDays?: number;
};

const defaultStaleAfterDays = 14;

export function buildWorktreeSafetySummary(
  worktree: ProjectWorktree,
  options: WorktreeSafetyOptions = {}
): WorktreeSafetySummary {
  const nowMs = normalizeNow(options.now);
  const staleAfterDays = options.staleAfterDays ?? defaultStaleAfterDays;
  const activity = worktreeActivity(worktree.lastActivity, nowMs, staleAfterDays);
  const primaryPath = options.primaryPath ? normalizePath(options.primaryPath) : '';
  const worktreePath = normalizePath(worktree.path);
  const isPrimaryCheckout =
    worktree.isMain === true || Boolean(primaryPath && primaryPath === worktreePath);
  const activeSessionCount = countOwnedPaths(worktreePath, options.activeSessionPaths);
  const savedWorkspaceCount = countOwnedPaths(worktreePath, options.savedWorkspacePaths);
  const deleteEligibility = worktree.deleteEligibility.toLowerCase();
  const isPrunable = worktreeIsPrunable(worktree);
  const isLocked = worktreeIsLocked(worktree);
  const isUntrackedOnly = worktreeHasUntrackedFiles(worktree) && !worktree.isDirty;
  const isDirty = worktreeIsDirty(worktree);
  const hasUnmergedCommits = worktreeHasUnmergedCommits(worktree);

  let kind: WorktreeSafetyKind = 'ready';
  let badge = 'Safe';
  let reason = 'Clean worktree';
  let recommendation = 'Review branch ownership, then remove from the main checkout when finished.';

  if (isPrimaryCheckout) {
    kind = 'protected';
    badge = 'Main';
    reason = 'Primary checkout';
    recommendation =
      'Keep this worktree as the repo anchor; clean branches from sibling worktrees instead.';
  } else if (activeSessionCount > 0) {
    kind = 'blocked';
    badge = 'Active';
    reason = `Active ${activeSessionCount === 1 ? 'session' : 'sessions'} owns this worktree`;
    recommendation = 'Resume, close, or move active agent sessions before cleanup.';
  } else if (isUntrackedOnly) {
    kind = 'blocked';
    badge = 'Untracked';
    reason = 'Untracked files';
    recommendation = 'Archive, commit, or intentionally discard untracked files before cleanup.';
  } else if (isDirty) {
    kind = 'blocked';
    badge = 'Dirty';
    reason = 'Uncommitted changes';
    recommendation = 'Open it, review git status, then archive, commit, or stash before cleanup.';
  } else if (hasUnmergedCommits) {
    kind = 'blocked';
    badge = 'Unmerged';
    reason = 'Local commits not on a remote branch';
    recommendation =
      'Inspect the commit list and merge, push, cherry-pick, or intentionally archive before cleanup.';
  } else if (isLocked) {
    kind = 'blocked';
    badge = 'Locked';
    reason = 'Locked worktree';
    recommendation = 'Audit the lock reason and unlock intentionally before cleanup.';
  } else if (isPrunable) {
    kind = 'review';
    badge = 'Missing';
    reason = 'Missing worktree path';
    recommendation =
      'Confirm the folder is intentionally gone, then prune stale Git worktree metadata from the main checkout.';
  } else if (savedWorkspaceCount > 0) {
    kind = 'review';
    badge = 'Workspace';
    reason = `Saved workspace ${savedWorkspaceCount === 1 ? 'snapshot' : 'snapshots'} point here`;
    recommendation = 'Restore, move, or delete saved workspace snapshots before removing this worktree.';
  } else if (activity.ageBucket === 'stale') {
    kind = 'ready';
    badge = 'Stale';
    reason = 'Clean and inactive';
    recommendation = 'Good cleanup candidate after confirming no active agent owns it.';
  } else if (deleteEligibility.includes('confirmation') || deleteEligibility.includes('unknown')) {
    kind = 'review';
    badge = 'Review';
    reason = 'Clean, needs confirmation';
    recommendation = 'Confirm no session owns it, then remove it from the main checkout.';
  }

  const auditCommand = isPrunable
    ? worktreePrunableAuditCommand(options.primaryPath)
    : worktreeAuditCommand(worktree);
  const backupCommand = worktreeBackupCommand(worktree, nowMs);
  const cleanupCommand = worktreeCleanupCommand(worktree, options.primaryPath);
  const decisionChecklist = worktreeDecisionChecklist({
    kind,
    badge,
    reason,
    ageBucket: activity.ageBucket,
    isPrimaryCheckout,
    activeSessionCount,
    savedWorkspaceCount
  });

  return {
    kind,
    ageBucket: activity.ageBucket,
    activeSessionCount,
    savedWorkspaceCount,
    badge,
    reason,
    recommendation,
    activityLabel: activity.label,
    auditCommand,
    backupCommand,
    cleanupCommand,
    decisionChecklist
  };
}

export function worktreeDecisionLane(summary: WorktreeSafetySummary): WorktreeDecisionLane {
  if (summary.kind === 'protected') {
    return {
      label: 'Keep',
      detail: 'Primary checkout; keep it as the repo anchor.',
      tone: 'protected'
    };
  }
  if (summary.activeSessionCount > 0) {
    return {
      label: 'Active',
      detail: 'Active sessions point at this worktree; resume or close them before cleanup.',
      tone: 'blocked'
    };
  }
  if (summary.badge === 'Dirty') {
    return {
      label: 'Backup',
      detail: 'Uncommitted changes need archive, commit, or stash before cleanup.',
      tone: 'backup'
    };
  }
  if (summary.badge === 'Untracked') {
    return {
      label: 'Backup files',
      detail: 'Untracked files need archive, commit, or intentional discard before cleanup.',
      tone: 'backup'
    };
  }
  if (summary.badge === 'Unmerged') {
    return {
      label: 'Save commits',
      detail: 'Local commits need push, merge, cherry-pick, or archive before cleanup.',
      tone: 'backup'
    };
  }
  if (summary.badge === 'Locked') {
    return {
      label: 'Locked',
      detail: 'Audit and intentionally unlock this worktree outside the app before cleanup.',
      tone: 'blocked'
    };
  }
  if (summary.badge === 'Missing') {
    return {
      label: 'Prune',
      detail: 'Missing path; confirm it is gone, then prune metadata from the main checkout.',
      tone: 'review'
    };
  }
  if (summary.badge === 'Workspace') {
    return {
      label: 'Workspace',
      detail: 'Saved workspace snapshots point at this worktree; clear ownership before cleanup.',
      tone: 'review'
    };
  }
  if (summary.kind === 'ready') {
    return {
      label: summary.ageBucket === 'stale' ? 'Stale clean' : 'Clean',
      detail: 'Clean worktree; remove after confirming ownership and task status.',
      tone: 'cleanup'
    };
  }
  return {
    label: 'Review',
    detail: 'Confirm ownership, task status, and active sessions before cleanup.',
    tone: 'review'
  };
}

export function worktreeAuditCommand(worktree: ProjectWorktree): string {
  return [
    'git', '-C', shellQuote(worktree.path), 'status', '--short', '--branch',
    '&&', 'git', '-C', shellQuote(worktree.path), 'branch', '-vv',
    '&&', 'git', '-C', shellQuote(worktree.path), 'log', '--oneline', '--decorate', '--max-count=8',
    '&&', 'git', '-C', shellQuote(worktree.path), 'log', '--branches', '--not', '--remotes',
    '--oneline', '--decorate', '--max-count=20'
  ].join(' ');
}

export function worktreeBackupCommand(worktree: ProjectWorktree, now: number | Date = Date.now()): string {
  if (worktreeIsPrunable(worktree)) {
    return '# Missing/prunable worktree path has no files to archive. Confirm it is intentionally gone, then prune metadata from the main checkout.';
  }
  const nowMs = normalizeNow(now);
  const timestamp = backupTimestamp(nowMs);
  const archiveDirectory = worktreeArchiveDirectory(worktree, nowMs);
  const gitInWorktree = ['git', '-C', shellQuote(worktree.path)].join(' ');
  return [
    `mkdir -p ${shellQuote(archiveDirectory)}`,
    `${gitInWorktree} status --short --branch > ${shellQuote(`${archiveDirectory}/status.txt`)}`,
    `${gitInWorktree} log --oneline --decorate --max-count=40 > ${shellQuote(`${archiveDirectory}/commits.txt`)}`,
    `${gitInWorktree} diff --binary > ${shellQuote(`${archiveDirectory}/unstaged.patch`)}`,
    `${gitInWorktree} diff --cached --binary > ${shellQuote(`${archiveDirectory}/staged.patch`)}`,
    `${gitInWorktree} ls-files --others --exclude-standard > ${shellQuote(`${archiveDirectory}/untracked.txt`)}`,
    `${gitInWorktree} bundle create ${shellQuote(`${archiveDirectory}/head.bundle`)} HEAD`,
    `${gitInWorktree} stash push --include-untracked -m ${shellQuote(`assembly backup ${worktree.branch} ${timestamp}`)}`
  ].join(' && ');
}

export function worktreeCleanupCommand(
  worktree: ProjectWorktree,
  primaryPath: string | null | undefined
): string {
  if (!primaryPath || normalizePath(primaryPath) === normalizePath(worktree.path)) {
    return '# Open the main checkout first, then run git worktree remove for this sibling path.';
  }
  if (worktreeIsPrunable(worktree)) {
    return ['git', '-C', shellQuote(primaryPath), 'worktree', 'prune'].join(' ');
  }
  return [
    'git', '-C', shellQuote(primaryPath), 'worktree', 'remove', shellQuote(worktree.path),
    '&&', 'git', '-C', shellQuote(primaryPath), 'worktree', 'prune'
  ].join(' ');
}

function worktreeDecisionChecklist(details: {
  kind: WorktreeSafetyKind;
  badge: string;
  reason: string;
  ageBucket: WorktreeAgeBucket;
  isPrimaryCheckout: boolean;
  activeSessionCount: number;
  savedWorkspaceCount: number;
}): string[] {
  if (details.isPrimaryCheckout) {
    return [
      'Keep this checkout as the repository anchor.',
      'Clean sibling worktrees instead of removing main.'
    ];
  }
  if (details.activeSessionCount > 0) {
    return [
      'Resume or close the active sessions using this path.',
      'Refresh sessions and worktrees before attempting cleanup.'
    ];
  }
  if (details.badge === 'Dirty') {
    return [
      'Inspect git status and uncommitted files.',
      'Archive, commit, or stash the changes before removal.',
      'Remove only after the worktree is clean or intentionally backed up.'
    ];
  }
  if (details.badge === 'Untracked') {
    return [
      'Inspect untracked files before cleanup.',
      'Archive, commit, or intentionally discard them before removal.',
      'Remove only after those files are recoverable or confirmed unnecessary.'
    ];
  }
  if (details.badge === 'Unmerged') {
    return [
      'Inspect local commits that are not on a remote branch.',
      'Push, merge, cherry-pick, or archive the branch before removal.',
      'Remove only after the branch is recoverable from another ref.'
    ];
  }
  if (details.badge === 'Locked') {
    return [
      'Inspect the Git worktree lock reason.',
      'Unlock only when you know no external process owns this worktree.',
      'Refresh worktrees before attempting cleanup.'
    ];
  }
  if (details.badge === 'Missing') {
    return [
      'Confirm the path is intentionally gone and not a disconnected volume.',
      'Run a dry-run prune from the main checkout.',
      'Prune stale metadata only after confirmation.'
    ];
  }
  if (details.badge === 'Workspace') {
    return [
      'Review saved workspace snapshots that point at this path.',
      'Restore, move, or delete stale workspace snapshots before removal.',
      'Refresh worktrees after clearing saved workspace ownership.'
    ];
  }
  if (details.kind === 'ready' && details.ageBucket === 'stale') {
    return [
      'Confirm no active session owns this stale path.',
      'Remove from the main checkout, then prune worktree metadata.'
    ];
  }
  if (details.kind === 'ready') {
    return [
      'Confirm branch ownership and task status.',
      'Remove from the main checkout when no session needs it.'
    ];
  }
  return [
    `Audit before cleanup: ${details.reason}.`,
    'Confirm ownership, task status, and active sessions before removal.'
  ];
}

function countOwnedPaths(
  worktreePath: string,
  ownedPaths: Array<string | null | undefined> | undefined
): number {
  if (!ownedPaths || ownedPaths.length === 0) return 0;
  return ownedPaths.filter((path) => {
    if (!path) return false;
    const sessionPath = normalizePath(path);
    return sessionPath === worktreePath || sessionPath.startsWith(`${worktreePath}/`);
  }).length;
}

function worktreeIsPrunable(worktree: ProjectWorktree): boolean {
  return (
    Boolean(worktree.isPrunable) ||
    worktreeEligibilityHasToken(worktree, 'prunable') ||
    worktreeEligibilityHasToken(worktree, 'missing')
  );
}

function worktreeIsLocked(worktree: ProjectWorktree): boolean {
  return Boolean(worktree.isLocked) || worktreeEligibilityHasToken(worktree, 'locked');
}

function worktreeIsDirty(worktree: ProjectWorktree): boolean {
  return (
    Boolean(worktree.isDirty) ||
    worktreeEligibilityHasToken(worktree, 'dirty') ||
    worktreeHasUntrackedFiles(worktree)
  );
}

function worktreeHasUntrackedFiles(worktree: ProjectWorktree): boolean {
  return worktreeEligibilityHasToken(worktree, 'untracked');
}

function worktreeHasUnmergedCommits(worktree: ProjectWorktree): boolean {
  return Boolean(worktree.hasUnmergedCommits) || worktreeEligibilityHasToken(worktree, 'unmerged');
}

function worktreeEligibilityHasToken(worktree: ProjectWorktree, token: string): boolean {
  const escapedToken = token.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  return new RegExp(`(^|[^a-z0-9])${escapedToken}($|[^a-z0-9])`, 'i').test(worktree.deleteEligibility);
}

function worktreePrunableAuditCommand(primaryPath: string | null | undefined): string {
  if (!primaryPath) {
    return '# Open the main checkout first, then run git worktree list --porcelain and git worktree prune --dry-run.';
  }
  const gitInPrimary = ['git', '-C', shellQuote(primaryPath)].join(' ');
  return [
    `${gitInPrimary} worktree list --porcelain`,
    `${gitInPrimary} worktree prune --dry-run --verbose`
  ].join(' && ');
}

function worktreeActivity(
  lastActivity: string | null,
  nowMs: number,
  staleAfterDays: number
): { label: string; ageBucket: WorktreeAgeBucket } {
  if (!lastActivity) return { label: 'activity unknown', ageBucket: 'unknown' };
  const epochMs = new Date(lastActivity).getTime();
  if (Number.isNaN(epochMs)) return { label: lastActivity, ageBucket: 'unknown' };
  const elapsedMs = Math.max(0, nowMs - epochMs);
  const dayMs = 24 * 60 * 60 * 1000;
  const ageLabel = formatRelativeSpan(elapsedMs);
  const ageBucket = elapsedMs >= staleAfterDays * dayMs ? 'stale' : 'active';
  return { label: ageLabel === 'just now' ? 'active just now' : `active ${ageLabel} ago`, ageBucket };
}

function formatRelativeSpan(elapsedMs: number): string {
  const minuteMs = 60 * 1000;
  const hourMs = 60 * minuteMs;
  const dayMs = 24 * hourMs;
  if (elapsedMs < minuteMs) return 'just now';
  if (elapsedMs < hourMs) return `${Math.floor(elapsedMs / minuteMs)}m`;
  if (elapsedMs < dayMs) return `${Math.floor(elapsedMs / hourMs)}h`;
  return `${Math.floor(elapsedMs / dayMs)}d`;
}

function backupTimestamp(nowMs: number): string {
  return new Date(nowMs).toISOString().replace(/[:.]/g, '-');
}

function worktreeArchiveDirectory(worktree: ProjectWorktree, nowMs: number): string {
  const repoSegment = safePathSegment(worktree.repo || 'repo');
  const branchSegment = safePathSegment(worktree.branch || 'worktree');
  const archiveName = safePathSegment(`${repoSegment}-${branchSegment}-${backupTimestamp(nowMs)}`);
  return `${worktreeArchiveRoot(worktree.path)}/${repoSegment}/${archiveName}`;
}

function worktreeArchiveRoot(worktreePath: string): string {
  const normalizedPath = normalizePath(worktreePath);
  const marker = '/worktrees/';
  const markerIndex = normalizedPath.indexOf(marker);
  if (markerIndex >= 0) return `${normalizedPath.slice(0, markerIndex)}/worktree-archives`;
  return `${parentPath(normalizedPath)}/worktree-archives`;
}

function parentPath(path: string): string {
  const trimmed = path.replace(/\/+$/, '');
  const lastSlash = trimmed.lastIndexOf('/');
  if (lastSlash <= 0) return '.';
  return trimmed.slice(0, lastSlash);
}

function safePathSegment(value: string): string {
  return value.trim().replace(/[^A-Za-z0-9._-]+/g, '-').replace(/^-+|-+$/g, '') || 'worktree';
}

function normalizeNow(now: number | Date | undefined): number {
  if (now instanceof Date) return now.getTime();
  return typeof now === 'number' ? now : Date.now();
}

function normalizePath(path: string): string {
  return path.replace(/\/+$/, '');
}

function shellQuote(value: string): string {
  return `'${value.replace(/'/g, "'\\''")}'`;
}

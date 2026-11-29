/**
 * Domain types and .NET WorktreeDto -> ProjectWorktree mapping for the Worktrees panel.
 */

import { extractGitTaskIDs } from '@/entities/git-repository';
import type { WorktreeDto } from '@/shared/api';
import { toEpochMs } from '@/shared/lib';

export interface ProjectWorktree {
  repo: string;
  path: string;
  branch: string;
  taskID: string | null;
  isMain?: boolean;
  isDirty: boolean;
  hasUnmergedCommits: boolean;
  isPrunable?: boolean;
  prunableReason?: string | null;
  isLocked?: boolean;
  lockedReason?: string | null;
  lastActivity: string | null;
  deleteEligibility: string;
}

export interface WorktreeRepositorySummary {
  path: string;
  ahead: number;
  behind: number;
  hasUpstream: boolean;
  error: string | null;
}

export interface ProjectWorktreeActionResult {
  message: string;
  worktrees: ProjectWorktree[];
}

export interface ProjectWorktreeArchiveResult extends ProjectWorktreeActionResult {
  archivePath: string;
}

function unpushedCountOf(value: WorktreeDto['unpushed']): number {
  if (typeof value === 'number') return Number.isFinite(value) ? value : 0;
  return value ? 1 : 0;
}

/** Converts one `.NET` `Worktree` record into the row shape the Worktrees panel evaluates. */
export function mapWorktreeDtoToProjectWorktree(dto: WorktreeDto, repo: string): ProjectWorktree {
  const branch = dto.branch?.trim() || (dto.head ? dto.head.slice(0, 7) : dto.isBare ? 'bare' : 'detached');
  const isDirty = Boolean(dto.isDirty);
  const hasUnmergedCommits = unpushedCountOf(dto.unpushed) > 0;
  const isLocked = Boolean(dto.locked);
  const isPrunable = Boolean(dto.prunable);
  const taskID = extractGitTaskIDs([dto.branch, dto.path].filter(Boolean).join(' '))[0] ?? null;

  const eligibilityTokens: string[] = [];
  if (isDirty) eligibilityTokens.push('dirty');
  if (hasUnmergedCommits) eligibilityTokens.push('unmerged');
  if (isLocked) eligibilityTokens.push('locked');
  if (isPrunable) eligibilityTokens.push('prunable');

  const lastActivity =
    dto.headCommittedAt != null && Number.isFinite(dto.headCommittedAt)
      ? new Date(toEpochMs(dto.headCommittedAt)).toISOString()
      : null;

  return {
    repo,
    path: dto.path,
    branch,
    taskID,
    isMain: Boolean(dto.isMain),
    isDirty,
    hasUnmergedCommits,
    isPrunable,
    prunableReason: null,
    isLocked,
    lockedReason: null,
    lastActivity,
    deleteEligibility: eligibilityTokens.join(' ')
  };
}

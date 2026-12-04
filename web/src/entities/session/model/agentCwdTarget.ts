/**
 * Pure Agent CWD follow state and workspace target priority resolution.
 * Zero runtime `@/` imports so Node unit tests (`node --test`) can execute directly.
 *
 * Right-panel target priority hierarchy:
 *   1. Explicit OpenAnotherProject Override (`folderOverride`)
 *   2. Agent CWD Follow View (`agentCwd` when following / auto-follow active)
 *   3. Session Active Checkout (`session.checkoutRoot ?? session.root`)
 *   4. Session Base Project Root (`sessionBaseProjectRoot`)
 *
 * Terminal target priority (non-destructive):
 *   1. Explicit OpenAnotherProject Override (`folderOverride`)
 *   2. Explicit Opt-in Terminal Folder (`explicitTerminalFolder` via "Open shell in <wt>")
 *   3. Session Active Checkout / Base Project Root (NEVER auto-rekeyed on `agentCwd` drift!)
 */

import type { WorkbenchTarget } from '@/shared/routing';
import type { SessionSummary } from './sessionSummary';

export type FolderViewTarget = Extract<WorkbenchTarget, { kind: 'folder-view' }>;

export interface AgentCwdChange {
  sessionId: string;
  machine: string;
  sessionFolder: string;
  observedFolder: string | null;
  observedBranch: string | null;
  observedRepoRoot: string | null;
  sameRepo: boolean;
  isWorktree: boolean;
  observedAt: string;
}

export type AgentCwdFollowMode = 'manual' | 'following' | 'paused' | 'dismissed';

export type WorkspaceTargetSource =
  | 'explicit-override'
  | 'agent-follow'
  | 'session-checkout'
  | 'project-root'
  | 'none';

export interface WorkspaceTargetResolution {
  target: WorkbenchTarget | null;
  source: WorkspaceTargetSource;
}

export interface ResolveWorkspaceTargetInput {
  folderOverride: FolderViewTarget | null;
  session: SessionSummary | null;
  sessionBaseProjectRoot?: string | null;
  agentCwd: AgentCwdChange | null;
  followMode: AgentCwdFollowMode;
  autoFollow: boolean;
  observedProjectId?: string | null;
}

export interface ResolveTerminalTargetInput {
  folderOverride: FolderViewTarget | null;
  explicitTerminalFolder: FolderViewTarget | null;
  session: SessionSummary | null;
  sessionBaseProjectRoot?: string | null;
}

export function normalizeCheckoutPath(path: string | null | undefined): string {
  const trimmed = (path ?? '').trim();
  if (!trimmed) return '';
  const withoutTrailing = trimmed.replace(/\/+$/, '');
  return withoutTrailing || (trimmed.startsWith('/') ? '/' : '');
}

export function folderBasename(path: string | null | undefined, fallback = 'checkout'): string {
  const clean = normalizeCheckoutPath(path);
  if (!clean) return fallback;
  const parts = clean.split('/').filter(Boolean);
  return parts.at(-1) ?? fallback;
}

export function isAgentCwdDrifted(
  change: AgentCwdChange | null | undefined,
  currentCheckout: string | null | undefined
): boolean {
  if (!change) return false;
  const observed = normalizeCheckoutPath(change.observedFolder);
  if (!observed) return false;
  const baseline = normalizeCheckoutPath(currentCheckout || change.sessionFolder);
  return observed !== baseline;
}

export function isAgentCwdFollowActive(
  followMode: AgentCwdFollowMode,
  autoFollow: boolean
): boolean {
  if (followMode === 'following') return true;
  if (followMode === 'paused' || followMode === 'dismissed') return false;
  return autoFollow;
}

export function buildAgentFollowFolderTarget(
  session: SessionSummary | null,
  agentCwd: AgentCwdChange | null,
  observedProjectId: string | null = null
): FolderViewTarget | null {
  if (!session || !agentCwd || agentCwd.sessionId !== session.id) return null;
  const currentCheckout = session.checkoutRoot ?? session.root ?? agentCwd.sessionFolder;
  if (!isAgentCwdDrifted(agentCwd, currentCheckout)) return null;
  const folder = normalizeCheckoutPath(agentCwd.observedFolder);
  if (!folder) return null;
  const projectId =
    observedProjectId?.trim() ||
    (agentCwd.sameRepo ? session.projectId?.trim() : '') ||
    session.projectId?.trim() ||
    '';
  if (!projectId) return null;
  return {
    kind: 'folder-view',
    machine: agentCwd.machine || session.machine || 'local',
    projectId,
    folder
  };
}

export function resolveWorkspaceTarget(
  input: ResolveWorkspaceTargetInput
): WorkspaceTargetResolution {
  if (input.folderOverride) {
    return { target: input.folderOverride, source: 'explicit-override' };
  }

  const session = input.session;
  if (!session) {
    return { target: null, source: 'none' };
  }

  if (isAgentCwdFollowActive(input.followMode, input.autoFollow)) {
    const followTarget = buildAgentFollowFolderTarget(
      session,
      input.agentCwd,
      input.observedProjectId ?? null
    );
    if (followTarget) {
      return { target: followTarget, source: 'agent-follow' };
    }
  }

  const activeCheckout = normalizeCheckoutPath(session.checkoutRoot ?? session.root);
  if (activeCheckout) {
    return {
      target: {
        kind: 'session',
        machine: session.machine || 'local',
        sessionId: session.id,
        projectId: session.projectId ?? null,
        checkoutRoot: activeCheckout
      },
      source: 'session-checkout'
    };
  }

  const baseRoot = normalizeCheckoutPath(input.sessionBaseProjectRoot);
  return {
    target: {
      kind: 'session',
      machine: session.machine || 'local',
      sessionId: session.id,
      projectId: session.projectId ?? null,
      checkoutRoot: baseRoot || null
    },
    source: baseRoot ? 'project-root' : 'session-checkout'
  };
}

/**
 * Resolves the active Terminal target while guaranteeing that live PTYs are NEVER
 * auto-rekeyed on `agentCwd` drift or right-panel follow mode toggles.
 */
export function resolveTerminalTarget(
  input: ResolveTerminalTargetInput
): WorkbenchTarget | null {
  if (input.folderOverride) return input.folderOverride;
  if (input.explicitTerminalFolder) return input.explicitTerminalFolder;
  const session = input.session;
  if (!session) return null;
  const activeCheckout =
    normalizeCheckoutPath(session.checkoutRoot ?? session.root) ||
    normalizeCheckoutPath(input.sessionBaseProjectRoot) ||
    null;
  return {
    kind: 'session',
    machine: session.machine || 'local',
    sessionId: session.id,
    projectId: session.projectId ?? null,
    checkoutRoot: activeCheckout
  };
}

/**
 * Computes the next per-session follow mode when the user explicitly returns to the
 * session checkout (via banner, picker, or Source Control worktree switch).
 */
export function followModeAfterReturnToSession(autoFollow: boolean): AgentCwdFollowMode {
  return autoFollow ? 'paused' : 'manual';
}

/**
 * Determines whether the Terminal tab should show its explicit-shell return banner.
 * Stays visible whenever an opt-in FolderView terminal is active (and not shadowed by
 * an explicit `OpenAnotherProject` override), even after `agentCwd` drift clears.
 */
export function shouldShowExplicitTerminalBanner(args: {
  sessionId: string | null;
  activeTab: string;
  folderOverride: FolderViewTarget | null;
  explicitTerminalFolder: FolderViewTarget | null;
}): boolean {
  return Boolean(
    args.sessionId &&
      args.activeTab === 'terminal' &&
      args.folderOverride === null &&
      args.explicitTerminalFolder !== null
  );
}

export function normalizeAgentCwdChange(
  key: string,
  raw: Partial<AgentCwdChange> | null | undefined
): AgentCwdChange | null {
  if (!raw) return null;
  const sessionId = (raw.sessionId || key || '').trim();
  if (!sessionId) return null;
  const observedFolder = normalizeCheckoutPath(raw.observedFolder);
  if (!observedFolder) return null;
  return {
    sessionId,
    machine: (raw.machine || 'local').trim() || 'local',
    sessionFolder: normalizeCheckoutPath(raw.sessionFolder),
    observedFolder,
    observedBranch: raw.observedBranch?.trim() || null,
    observedRepoRoot: normalizeCheckoutPath(raw.observedRepoRoot) || null,
    sameRepo: Boolean(raw.sameRepo),
    isWorktree: Boolean(raw.isWorktree),
    observedAt: typeof raw.observedAt === 'string' ? raw.observedAt : ''
  };
}

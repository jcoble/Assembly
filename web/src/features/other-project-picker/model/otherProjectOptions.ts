/**
 * Pure grouping, path-formatting, worktree-labeling (TSK-1556), agent-CWD tagging,
 * and active-session collision rules for the cross-project checkout/folder switcher
 * (`OtherProjectPicker`).
 *
 * Uses `import type` only for `@/` references so Node unit tests (`node --test`)
 * can execute this module directly without a Vite alias loader.
 */

import type { MachineSummary } from '@/entities/machine';
import type { ProjectRecord } from '@/entities/project';
import type { SessionSummary } from '@/entities/session';
import type { WorktreeDto } from '@/shared/api';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

const REMOTE_SCHEME = 'assembly-remote://';

/** A folder the right panel can inspect instead of the session's own checkout. */
export interface OtherProjectOption {
  projectId: string;
  machine: string;
  /** Machine-qualified path key (local path or `assembly-remote://<machine>/<path>`). */
  path: string;
  /** Native path on `machine` (used for `FolderView.Id`). */
  folder: string;
  label: string;
  detail: string;
  worktree: boolean;
  isCurrent: boolean;
  agentHere: boolean;
}

export interface OtherProjectGroup {
  machine: string;
  label: string;
  isRemote: boolean;
  options: OtherProjectOption[];
}

export interface OtherProjectOptionsContext {
  agentCwd?: {
    machine: string;
    observedFolder: string | null;
  } | null;
  currentCheckout?: {
    machine: string;
    folder: string | null;
  } | null;
}

function trimSlash(path: string | null | undefined): string {
  const trimmed = (path ?? '').trim();
  if (!trimmed) return '';
  const withoutTrailing = trimmed.replace(/\/+$/, '');
  return withoutTrailing || (trimmed.startsWith('/') ? '/' : '');
}

function isConnectedMachine(machine: MachineSummary): boolean {
  return Boolean(
    machine.reachable ||
      machine.connected ||
      machine.local ||
      machine.kind === 'local' ||
      machine.status === 'connected'
  );
}

function encodeRemotePath(machine: string, remotePath: string): string {
  const normalized = remotePath.startsWith('/') ? remotePath : `/${remotePath}`;
  return `${REMOTE_SCHEME}${encodeURIComponent(machine)}${normalized}`;
}

function stripRedundantProjectPrefix(folderName: string, prefixes: readonly string[]): string {
  const lowerFolder = folderName.toLowerCase();
  for (const rawPrefix of prefixes) {
    const prefix = rawPrefix.trim();
    if (!prefix) continue;
    const lowerPrefix = prefix.toLowerCase();
    if (!lowerFolder.startsWith(lowerPrefix)) continue;
    const rest = folderName.slice(prefix.length);
    if (rest.length >= 2 && (rest[0] === '-' || rest[0] === '_' || rest[0] === ' ')) {
      const stripped = rest.slice(1).trim();
      if (stripped) return stripped;
    }
  }
  return folderName;
}

/**
 * Formats a worktree label without repeating the parent project's name or root folder
 * prefix (TSK-1556).
 */
export function formatWorktreeOptionLabel(
  worktreePath: string,
  branch: string | null | undefined,
  projectTitle: string,
  projectRootPath: string
): string {
  const native = trimSlash(worktreePath);
  const rawFolderName = native.split('/').at(-1) ?? native;
  const rootName = trimSlash(projectRootPath).split('/').at(-1) ?? '';
  const displayName = stripRedundantProjectPrefix(rawFolderName, [projectTitle, rootName]);
  const cleanBranch = (branch ?? '').trim();
  if (!cleanBranch) return displayName;
  if (
    cleanBranch.toLowerCase() === displayName.toLowerCase() ||
    cleanBranch.toLowerCase() === rawFolderName.toLowerCase()
  ) {
    return displayName;
  }
  return `${displayName} — ${cleanBranch}`;
}

/** A folder under a home directory, shown from `~`. */
export function otherProjectShortPath(path: string): string {
  return path.replace(/^\/(?:home|Users)\/[^/]+(?=\/|$)/, '~');
}

/** A path longer than `max` characters, cut in the middle so its start and last folder stay readable. */
export function otherProjectMiddleTruncatePath(path: string, max: number): string {
  if (path.length <= max) return path;
  const slashIndex = path.lastIndexOf('/');
  if (slashIndex <= 0) {
    return max > 1 ? `${path.slice(0, max - 1)}…` : '…';
  }
  const last = path.slice(slashIndex);
  const keep = max - last.length - 1;
  return keep > 0 ? `${path.slice(0, keep)}…${last}` : `…${last}`;
}

export function otherProjectMachineLabel(
  machine: string,
  machines: readonly MachineSummary[],
  localLabel = getLocalMachineLabel()
): string {
  if (!machine || machine === 'local') return localLabel;
  const match = machines.find((candidate) => candidate.name === machine);
  return match?.name ?? machine;
}

/**
 * Projects on this machine, then on each connected remote machine, each followed by its
 * non-root, non-prunable, non-bare worktrees. Worktrees are keyed by `project.id`.
 */
export function buildOtherProjectGroups(
  projects: readonly ProjectRecord[],
  machines: readonly MachineSummary[],
  worktreesByProjectId: Readonly<Record<string, readonly WorktreeDto[]>>,
  context: OtherProjectOptionsContext = {}
): OtherProjectGroup[] {
  const activeProjects = projects.filter((project) => !project.removedAt);
  const remoteMachineNames = machines
    .filter((machine) => !machine.local && machine.kind !== 'local' && isConnectedMachine(machine))
    .map((machine) => machine.name);

  const orderedMachines = ['local', ...new Set(remoteMachineNames)];
  const agentMachine = context.agentCwd?.observedFolder
    ? (context.agentCwd.machine || 'local')
    : null;
  const agentFolder = trimSlash(context.agentCwd?.observedFolder);
  const currentMachine = context.currentCheckout?.folder
    ? (context.currentCheckout.machine || 'local')
    : null;
  const currentFolder = trimSlash(context.currentCheckout?.folder);

  return orderedMachines
    .map((machine) => {
      const options = activeProjects
        .filter((project) => (project.machine || 'local') === machine)
        .flatMap<OtherProjectOption>((project) => {
          const rootNative = trimSlash(project.rootPath);
          const rootQualified =
            machine === 'local' ? rootNative : encodeRemotePath(machine, rootNative);
          const worktrees = (worktreesByProjectId[project.id] ?? [])
            .filter((wt) => !wt.prunable && !wt.isBare && trimSlash(wt.path) !== rootNative)
            .map<OtherProjectOption>((wt) => {
              const native = trimSlash(wt.path);
              return {
                projectId: project.id,
                machine,
                path: machine === 'local' ? native : encodeRemotePath(machine, native),
                folder: native,
                label: formatWorktreeOptionLabel(native, wt.branch, project.title, rootNative),
                detail: otherProjectShortPath(native),
                worktree: true,
                isCurrent: currentMachine === machine && currentFolder === native,
                agentHere: Boolean(agentFolder) && agentMachine === machine && agentFolder === native
              };
            });

          return [
            {
              projectId: project.id,
              machine,
              path: rootQualified,
              folder: rootNative,
              label: project.title,
              detail: otherProjectShortPath(rootNative),
              worktree: false,
              isCurrent: currentMachine === machine && currentFolder === rootNative,
              agentHere:
                Boolean(agentFolder) && agentMachine === machine && agentFolder === rootNative
            },
            ...worktrees
          ];
        });

      const isRemote = machine !== 'local';
      const baseLabel = otherProjectMachineLabel(machine, machines);
      return {
        machine,
        label: isRemote ? `${baseLabel} (Connected)` : baseLabel,
        isRemote,
        options
      };
    })
    .filter((group) => group.options.length > 0);
}

/**
 * Resolves the registered project ID for an observed agent CWD folder on `machine`,
 * preferring exact/prefix root matches before falling back to `fallbackProjectId` on `sameRepo`.
 */
export function resolveProjectIdForObservedFolder(args: {
  machine: string;
  observedFolder: string | null;
  observedRepoRoot: string | null;
  sameRepo: boolean;
  projects: readonly ProjectRecord[];
  fallbackProjectId: string | null;
}): string | null {
  const folder = trimSlash(args.observedFolder);
  if (!folder) return null;
  const repoRoot = trimSlash(args.observedRepoRoot);
  const normalizedMachine = args.machine || 'local';

  if (args.sameRepo && args.fallbackProjectId) {
    return args.fallbackProjectId;
  }

  const activeProjects = args.projects.filter(
    (project) => !project.removedAt && (project.machine || 'local') === normalizedMachine
  );

  for (const project of activeProjects) {
    const root = trimSlash(project.rootPath);
    if (!root) continue;
    if (root === folder || (repoRoot && root === repoRoot)) {
      return project.id;
    }
  }

  for (const project of activeProjects) {
    const root = trimSlash(project.rootPath);
    if (!root) continue;
    if (folder.startsWith(`${root}/`)) {
      return project.id;
    }
  }

  return args.fallbackProjectId ?? null;
}

/**
 * Finds another active/working session whose checkout overlaps `folder` on `machine`.
 * Overlapping checkouts stay read-only while viewed so we never disturb a running agent.
 */
export function findSessionWorkingInFolder(
  machine: string,
  folder: string,
  sessions: readonly SessionSummary[],
  excludeSessionId: string | null = null
): SessionSummary | null {
  const target = trimSlash(folder);
  if (!target) return null;
  const normalizedMachine = machine || 'local';

  return (
    sessions.find((session) => {
      if (excludeSessionId && session.id === excludeSessionId) return false;
      const sessionMachine = session.machine || 'local';
      if (sessionMachine !== normalizedMachine) return false;
      const status = (session.status ?? '').toLowerCase();
      const active = status === 'working' || status === 'running' || status === 'busy';
      if (!active) return false;
      const cwd = trimSlash(session.checkoutRoot ?? session.root ?? '');
      if (!cwd) return false;
      return cwd === target || cwd.startsWith(`${target}/`) || target.startsWith(`${cwd}/`);
    }) ?? null
  );
}

export function describeOtherProjectReadOnlyReason(working: SessionSummary | null): string | null {
  if (!working) return null;
  const name = working.title?.trim() ? `"${working.title.trim()}"` : 'Another session';
  return `Read-only while ${name} works here.`;
}

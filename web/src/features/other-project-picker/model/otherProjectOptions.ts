/**
 * Pure grouping, path-formatting, and active-session collision rules for the
 * cross-project checkout/folder switcher (`OtherProjectPicker`).
 */

import { isMachineConnected, type MachineSummary } from '@/entities/machine';
import type { ProjectRecord } from '@/entities/project';
import type { SessionSummary } from '@/entities/session';
import type { WorktreeDto } from '@/shared/api';
import { encodeRemoteWorkspacePath } from '../../../shared/lib/remoteWorkspacePaths.ts';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

/** A folder the right panel can inspect instead of the session's own checkout. */
export interface OtherProjectOption {
  projectId: string;
  machine: string;
  /** Machine-qualified path key (local path or `remote:<machine>:<path>`). */
  path: string;
  /** Native path on `machine` (used for `FolderView.Id`). */
  folder: string;
  label: string;
  detail: string;
  worktree: boolean;
}

export interface OtherProjectGroup {
  machine: string;
  label: string;
  options: OtherProjectOption[];
}

function trimSlash(path: string): string {
  return path.trim().replace(/\/+$/, '');
}

/** A folder under a home directory, shown from `~`. */
export function otherProjectShortPath(path: string): string {
  return path.replace(/^\/(?:home|Users)\/[^/]+(?=\/|$)/, '~');
}

/** A path longer than `max` characters, cut in the middle so its start and last folder stay readable. */
export function otherProjectMiddleTruncatePath(path: string, max: number): string {
  if (path.length <= max) return path;
  const last = path.slice(path.lastIndexOf('/'));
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
 * non-root worktrees. Worktrees are keyed by `project.id`.
 */
export function buildOtherProjectGroups(
  projects: readonly ProjectRecord[],
  machines: readonly MachineSummary[],
  worktreesByProjectId: Readonly<Record<string, readonly WorktreeDto[]>>
): OtherProjectGroup[] {
  const activeProjects = projects.filter((project) => !project.removedAt);
  const remoteMachineNames = machines
    .filter((machine) => !machine.local && machine.kind !== 'local' && isMachineConnected(machine))
    .map((machine) => machine.name);

  const orderedMachines = ['local', ...new Set(remoteMachineNames)];

  return orderedMachines
    .map((machine) => {
      const options = activeProjects
        .filter((project) => (project.machine || 'local') === machine)
        .flatMap<OtherProjectOption>((project) => {
          const rootNative = trimSlash(project.rootPath);
          const rootQualified =
            machine === 'local' ? rootNative : encodeRemoteWorkspacePath(machine, rootNative);
          const worktrees = (worktreesByProjectId[project.id] ?? [])
            .filter((wt) => trimSlash(wt.path) !== rootNative)
            .map<OtherProjectOption>((wt) => {
              const native = trimSlash(wt.path);
              const folderName = native.split('/').at(-1) ?? native;
              const branch = (wt.branch ?? '').trim();
              return {
                projectId: project.id,
                machine,
                path: machine === 'local' ? native : encodeRemoteWorkspacePath(machine, native),
                folder: native,
                label: branch && branch !== folderName ? `${folderName} — ${branch}` : folderName,
                detail: otherProjectShortPath(native),
                worktree: true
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
              worktree: false
            },
            ...worktrees
          ];
        });

      return {
        machine,
        label: otherProjectMachineLabel(machine, machines),
        options
      };
    })
    .filter((group) => group.options.length > 0);
}

/**
 * Finds another active/working session whose checkout overlaps `folder` on `machine`.
 * Overlapping checkouts stay read-only while viewed so we never disturb a running agent.
 */
export function findSessionWorkingInFolder(
  machine: string,
  folder: string,
  sessions: readonly SessionSummary[],
  excludeSessionId?: string | null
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
      if (!cwd) return null;
      return cwd === target || cwd.startsWith(`${target}/`) || target.startsWith(`${cwd}/`);
    }) ?? null
  );
}

export function describeOtherProjectReadOnlyReason(working: SessionSummary | null): string | null {
  if (!working) return null;
  const name = working.title?.trim() ? `"${working.title.trim()}"` : 'Another session';
  return `${name} is working in this folder, so it is read-only here.`;
}

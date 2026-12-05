/**
 * Plain rules for the Projects screen and folder picker.
 * Ported 1:1 from mac-command-bar/tauri-svelte-preview/src/lib/shell/projects/projects.ts.
 */

import type { ProjectRecord } from '@/entities/project';
import { formatAge, toEpochMs } from '../../../shared/lib/relativeTime.ts';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

export interface ProjectMachineProfile {
  id: string;
  name: string;
  sshTarget?: string | null;
  connected: boolean;
}

export interface FolderChildEntry {
  name: string;
  fullPath: string;
}

/**
 * Two letters for a project: the first letters of its first and last word, or
 * the first and last letter of a single word (mac-command-bar -> MB,
 * EdiPlatform -> EM).
 */
export function projectBadge(title: string): string {
  const words = title.split(/[^A-Za-z0-9]+/).filter(Boolean);
  if (words.length > 1) return `${words[0][0]}${words.at(-1)![0]}`.toUpperCase();
  const word = words[0] ?? '';
  return (word.length > 1 ? `${word[0]}${word.at(-1)}` : word).toUpperCase();
}

/** Projects on this Mac or a saved remote machine, in registry order. */
export function visibleProjects(
  projects: readonly ProjectRecord[],
  savedProfileIds: readonly string[]
): ProjectRecord[] {
  return projects.filter(
    (project) =>
      project.removedAt == null &&
      (project.machine === 'local' || savedProfileIds.includes(project.machine))
  );
}

/** Projects on `machine` (all machines when null) whose name or folder contains `query`, ignoring case. */
export function filterProjects(
  projects: readonly ProjectRecord[],
  machine: string | null,
  query: string
): ProjectRecord[] {
  const needle = query.trim().toLowerCase();
  return projects.filter(
    (project) =>
      (machine === null || project.machine === machine) &&
      (!needle ||
        project.title.toLowerCase().includes(needle) ||
        project.rootPath.toLowerCase().includes(needle))
  );
}

/** How many projects each machine has, keyed by machine id. */
export function projectCountsByMachine(projects: readonly ProjectRecord[]): Record<string, number> {
  const counts: Record<string, number> = {};
  for (const project of projects) counts[project.machine] = (counts[project.machine] ?? 0) + 1;
  return counts;
}

/** A folder under a home directory, shown from `~`. */
export function shortProjectPath(path: string): string {
  return path.replace(/^\/(?:home|Users)\/[^/]+(?=\/|$)/, '~');
}

/** A path longer than `max` characters, cut in the middle so its start and its last folder stay readable. */
export function middleTruncatePath(path: string, max: number): string {
  if (path.length <= max) return path;
  const last = path.slice(path.lastIndexOf('/'));
  const keep = max - last.length - 1;
  return keep > 0 ? `${path.slice(0, keep)}…${last}` : `…${last}`;
}

/** When the project was last used, as the short age the app prints elsewhere ("5m", "2h", "3d"); empty if never. */
export function projectLastUsedLabel(lastUsedAt: number | null | undefined, now: Date): string {
  if (lastUsedAt === null || lastUsedAt === undefined) return '';
  return formatAge(new Date(toEpochMs(lastUsedAt)).toISOString(), now);
}

export function projectMachineLabel(
  machine: string,
  profiles: readonly { id: string; name: string }[],
  localLabel = getLocalMachineLabel()
): string {
  if (machine === 'local') return localLabel;
  return profiles.find((profile) => profile.id === machine)?.name ?? machine ?? 'Remote machine';
}

/**
 * Whether the Add project path names a folder to create: its parent is the
 * listed folder and a direct check confirmed the path does not exist.
 */
export function isNewFolderPath(
  path: string,
  listing: { path: string; directories: readonly string[] } | null,
  pathExists: boolean
): boolean {
  const trimmed = path.trim().replace(/\/+$/, '');
  const slash = trimmed.lastIndexOf('/');
  const name = trimmed.slice(slash + 1);
  const parent = trimmed.slice(0, slash) || '/';
  return (
    Boolean(listing) &&
    slash >= 0 &&
    parent === listing!.path &&
    name !== '' &&
    name !== '.' &&
    name !== '..' &&
    !pathExists
  );
}

/**
 * Splits a requested folder path into `{ parentPath, name }` for `.NET` `createProject`.
 */
export function splitNewFolderPath(path: string): { parentPath: string; name: string } | null {
  const trimmed = path.trim().replace(/\/+$/, '');
  const slash = trimmed.lastIndexOf('/');
  if (slash < 0) return null;
  const name = trimmed.slice(slash + 1);
  if (!name || name === '.' || name === '..') return null;
  const parentPath = trimmed.slice(0, slash) || '/';
  return { parentPath, name };
}

/**
 * Normalizes one entry from `.NET` `projects/folders` (which returns full canonical paths)
 * or a relative directory name into `{ name, fullPath }`.
 */
export function folderChildEntry(parentPath: string, entry: string): FolderChildEntry {
  const cleaned = entry.replace(/\/+$/, '');
  if (cleaned.startsWith('/')) {
    const slash = cleaned.lastIndexOf('/');
    const name = slash >= 0 ? cleaned.slice(slash + 1) : cleaned;
    return { name: name || cleaned, fullPath: cleaned };
  }
  const base = parentPath.endsWith('/') ? parentPath : `${parentPath}/`;
  return { name: cleaned, fullPath: `${base}${cleaned}` };
}

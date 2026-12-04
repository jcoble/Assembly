/**
 * Pure path normalization, folder filtering, prefix-first sorting, dotfile toggling,
 * repo title inference, and parent-repo guard evaluation for Project Setup.
 */

export interface FolderEntry {
  name: string;
  path: string;
  isGit: boolean;
  alreadyAddedProjectId: string | null;
  branch?: string | null;
}

export interface FolderMatchSpan {
  text: string;
  matched: boolean;
}

export interface FilteredFolderEntry extends FolderEntry {
  matchSpans: FolderMatchSpan[];
  matchRank: number;
}

export interface FolderListingLike {
  path: string;
  directories?: readonly string[];
  entries?: readonly {
    name: string;
    path: string;
    isGit?: boolean;
    alreadyAddedProjectId?: string | null;
    branch?: string | null;
  }[];
}

export interface ExistingProjectRef {
  id: string;
  machine: string;
  rootPath: string;
  removedAt?: number | null;
}

export interface FolderInspectLike {
  inspection: {
    rootPath: string;
    title: string;
    repoKey: string | null;
    isGit: boolean;
    commonDir: string | null;
    unborn: boolean;
    branch?: string | null;
  };
  existingProject: { id: string; title: string; rootPath: string; machine: string } | null;
  isLinkedWorktree: boolean;
  mainCheckoutPath: string | null;
}

export type ParentRepoGuardState =
  | { blocked: false }
  | {
      blocked: true;
      repoRoot: string;
      repoName: string;
      suggestedParent: string;
      isLinkedWorktree: boolean;
      mainCheckoutPath: string | null;
    };

/** Trims, expands `~` when `homePath` is known, collapses duplicate slashes, and drops trailing slash (except `/`). */
export function normalizeFolderPath(raw: string, homePath = ''): string {
  const trimmed = raw.trim();
  if (!trimmed) return '';
  let expanded = trimmed;
  const cleanHome = homePath.trim().replace(/\/+$/, '');
  if (cleanHome) {
    if (expanded === '~') {
      expanded = cleanHome;
    } else if (expanded.startsWith('~/')) {
      expanded = `${cleanHome}/${expanded.slice(2)}`;
    }
  }
  const collapsed = expanded.replace(/\/{2,}/g, '/');
  if (collapsed === '/') return '/';
  return collapsed.replace(/\/+$/, '');
}

/** Returns the parent directory of a POSIX path, stopping cleanly at `/`. */
export function parentFolderPath(path: string): string {
  const normalized = normalizeFolderPath(path);
  if (!normalized || normalized === '/') return '/';
  if (normalized === '~') return '~';
  const slash = normalized.lastIndexOf('/');
  if (slash < 0) return normalized;
  if (slash === 0) return '/';
  return normalized.slice(0, slash);
}

/** Returns the final path segment of a folder path, or `/` for filesystem root. */
export function folderBaseName(path: string): string {
  const normalized = normalizeFolderPath(path);
  if (!normalized) return '';
  if (normalized === '/') return '/';
  const slash = normalized.lastIndexOf('/');
  return slash >= 0 ? normalized.slice(slash + 1) : normalized;
}

/** Shortens `/Users/<name>/...` or `/home/<name>/...` to `~/...` for compact display. */
export function shortDisplayPath(path: string): string {
  return normalizeFolderPath(path).replace(/^\/(?:home|Users)\/[^/]+(?=\/|$)/, '~');
}

/** Derives a human-friendly default project title from a folder path. */
export function suggestProjectTitleFromPath(path: string): string {
  const base = folderBaseName(path);
  if (!base || base === '/' || base === '~') return '';
  return base;
}

/** Derives a default project title from a Git HTTPS, SSH, or local path repository source. */
export function suggestProjectTitleFromUrl(url: string): string {
  const trimmed = url.trim().replace(/\/+$/, '');
  if (!trimmed) return '';
  const withoutGit = trimmed.replace(/\.git$/i, '').replace(/\/+$/, '');
  const lastSep = Math.max(withoutGit.lastIndexOf('/'), withoutGit.lastIndexOf(':'));
  const candidate = lastSep >= 0 ? withoutGit.slice(lastSep + 1) : withoutGit;
  return candidate.replace(/[^A-Za-z0-9._\-\s]/g, '').trim();
}

/**
 * Converts a user-entered project name into the folder name created on disk.
 * Preserves exact developer names without spaces (`Assembly`, `billing-api`); converts spaces to hyphens.
 */
export function sanitizeProjectFolderSlug(name: string): string {
  const trimmed = name.trim();
  if (!trimmed) return '';
  if (!/\s/.test(trimmed)) return trimmed;
  return trimmed
    .toLowerCase()
    .replace(/\s+/g, '-')
    .replace(/-{2,}/g, '-')
    .replace(/^-+|-+$/g, '');
}

/** Validates a user-entered project/folder name before creation. */
export function validateProjectFolderName(name: string): string | null {
  const trimmed = name.trim();
  if (!trimmed) return null;
  if (trimmed.includes('/') || trimmed.includes('\\')) {
    return 'A project name cannot contain / or \\.';
  }
  if (trimmed === '.' || trimmed === '..') {
    return 'Choose a valid folder name.';
  }
  const slug = sanitizeProjectFolderSlug(trimmed);
  if (!slug || slug === '.' || slug === '..') {
    return 'Choose a valid folder name.';
  }
  return null;
}

/**
 * Normalizes a `projects/folders` response into structured `FolderEntry[]`,
 * preferring `listing.entries` and gracefully falling back to `listing.directories`.
 */
export function normalizeFolderListingEntries(
  listing: FolderListingLike | null,
  existingProjects: readonly ExistingProjectRef[] = [],
  machine = 'local'
): FolderEntry[] {
  if (!listing) return [];

  const addedByPath = new Map<string, string>();
  for (const project of existingProjects) {
    if (project.removedAt != null) continue;
    if ((project.machine || 'local') !== (machine || 'local')) continue;
    const norm = normalizeFolderPath(project.rootPath);
    if (norm) addedByPath.set(norm, project.id);
  }

  const basePath = normalizeFolderPath(listing.path);
  const seen = new Set<string>();
  const out: FolderEntry[] = [];

  if (Array.isArray(listing.entries)) {
    for (const raw of listing.entries) {
      const fullPath = normalizeFolderPath(raw.path);
      const name = (raw.name || folderBaseName(fullPath)).trim();
      if (!name || !fullPath || seen.has(fullPath)) continue;
      seen.add(fullPath);
      out.push({
        name,
        path: fullPath,
        isGit: Boolean(raw.isGit),
        alreadyAddedProjectId: raw.alreadyAddedProjectId ?? addedByPath.get(fullPath) ?? null,
        branch: raw.branch ?? null
      });
    }
    return out;
  }

  for (const rawDir of listing.directories ?? []) {
    const cleaned = rawDir.trim().replace(/\/+$/, '');
    if (!cleaned) continue;
    const fullPath = cleaned.startsWith('/')
      ? normalizeFolderPath(cleaned)
      : normalizeFolderPath(basePath === '/' ? `/${cleaned}` : `${basePath}/${cleaned}`);
    const name = folderBaseName(fullPath);
    if (!name || !fullPath || seen.has(fullPath)) continue;
    seen.add(fullPath);
    out.push({
      name,
      path: fullPath,
      isGit: false,
      alreadyAddedProjectId: addedByPath.get(fullPath) ?? null,
      branch: null
    });
  }

  return out;
}

const WORD_BOUNDARY_RE = /[-_.\s]/;

function buildMatchSpans(name: string, matchStart: number, matchLength: number): FolderMatchSpan[] {
  if (matchStart < 0 || matchLength <= 0) {
    return [{ text: name, matched: false }];
  }
  const spans: FolderMatchSpan[] = [];
  if (matchStart > 0) {
    spans.push({ text: name.slice(0, matchStart), matched: false });
  }
  spans.push({ text: name.slice(matchStart, matchStart + matchLength), matched: true });
  if (matchStart + matchLength < name.length) {
    spans.push({ text: name.slice(matchStart + matchLength), matched: false });
  }
  return spans;
}

function findBoundaryMatchIndex(lowerName: string, lowerQuery: string): number {
  let idx = lowerName.indexOf(lowerQuery);
  while (idx >= 0) {
    if (idx === 0 || WORD_BOUNDARY_RE.test(lowerName[idx - 1])) {
      return idx;
    }
    idx = lowerName.indexOf(lowerQuery, idx + 1);
  }
  return -1;
}

/**
 * Filters and ranks folders for live picker search:
 *   - Hides dotfiles unless `includeHidden` is true or the trimmed query explicitly starts with `.`.
 *   - Ranks exact (0) < prefix (1) < word-boundary (2) < substring (3), tie-breaking alphabetically.
 */
export function filterAndSortFolders(
  entries: readonly FolderEntry[],
  filter: string,
  includeHidden = false
): FilteredFolderEntry[] {
  const query = filter.trim();
  const queryLower = query.toLowerCase();
  const allowHidden = includeHidden || query.startsWith('.');

  const matched: FilteredFolderEntry[] = [];

  for (const entry of entries) {
    if (!allowHidden && entry.name.startsWith('.')) continue;

    if (!queryLower) {
      matched.push({
        ...entry,
        matchSpans: [{ text: entry.name, matched: false }],
        matchRank: 0
      });
      continue;
    }

    const nameLower = entry.name.toLowerCase();
    if (nameLower === queryLower) {
      matched.push({
        ...entry,
        matchSpans: buildMatchSpans(entry.name, 0, entry.name.length),
        matchRank: 0
      });
      continue;
    }

    if (nameLower.startsWith(queryLower)) {
      matched.push({
        ...entry,
        matchSpans: buildMatchSpans(entry.name, 0, query.length),
        matchRank: 1
      });
      continue;
    }

    const boundaryIdx = findBoundaryMatchIndex(nameLower, queryLower);
    if (boundaryIdx >= 0) {
      matched.push({
        ...entry,
        matchSpans: buildMatchSpans(entry.name, boundaryIdx, query.length),
        matchRank: 2
      });
      continue;
    }

    const subIdx = nameLower.indexOf(queryLower);
    if (subIdx >= 0) {
      matched.push({
        ...entry,
        matchSpans: buildMatchSpans(entry.name, subIdx, query.length),
        matchRank: 3
      });
    }
  }

  matched.sort((a, b) => {
    if (a.matchRank !== b.matchRank) return a.matchRank - b.matchRank;
    const cmp = a.name.toLowerCase().localeCompare(b.name.toLowerCase());
    if (cmp !== 0) return cmp;
    return a.name.localeCompare(b.name);
  });

  return matched;
}

/**
 * Evaluates whether a target parent folder for "New project" or "Clone repository"
 * sits at or inside an existing Git repository, returning 1-click recovery targets.
 */
export function evaluateParentRepoGuard(
  inspectionResult: FolderInspectLike | null,
  parentPath: string
): ParentRepoGuardState {
  if (!inspectionResult || !inspectionResult.inspection?.isGit) {
    return { blocked: false };
  }

  const normalizedParent = normalizeFolderPath(parentPath);
  const repoRoot = normalizeFolderPath(inspectionResult.inspection.rootPath || normalizedParent);
  const mainCheckout = inspectionResult.mainCheckoutPath
    ? normalizeFolderPath(inspectionResult.mainCheckoutPath)
    : null;
  const repoName =
    inspectionResult.inspection.title?.trim() || folderBaseName(repoRoot) || 'this repository';
  const suggestedParent = parentFolderPath(repoRoot || normalizedParent);

  return {
    blocked: true,
    repoRoot,
    repoName,
    suggestedParent,
    isLinkedWorktree: Boolean(inspectionResult.isLinkedWorktree),
    mainCheckoutPath: mainCheckout
  };
}

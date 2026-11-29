export type SessionMarkState = 'working' | 'done' | 'settled';
export type RailSort = 'recent' | 'name';
export type RailDir = 'desc' | 'asc';

export interface RailGroupBy {
  status: boolean;
  project: boolean;
}

export interface RailView {
  groupBy: RailGroupBy;
  sort: RailSort;
  dir: RailDir;
}

export interface RailFilters {
  provider: string[];
  status: SessionMarkState[];
  location: ('local' | 'remote')[];
}

export interface RailCursor {
  section: number;
  group: string;
  repoUrl: string;
  header: number;
  ordering: string;
}

export interface RailTotals {
  needs: number;
}

export interface ExpectedRowSource {
  routeMachine?: string | null;
  machine?: string | null;
  [key: string]: unknown;
}

export interface RailEntry {
  sessionId: string;
  kind: 'section' | 'project' | 'session' | string;
  section: string;
  agent: string;
  repoUrl: string;
  group: string;
  count: number;
  machines: string[];
  title?: string | null;
  machine?: string | null;
  updatedAt: number;
  completedAt?: number | null;
  running: boolean;
  failed: boolean;
  unread: boolean;
  branch?: string | null;
  icon: string;
  sectionIndex: number;
  header: number;
  ordering: string;
  preview?: string | null;
  parentSessionId?: string | null;
  depth: number;
  pinnedAt?: number | null;
  orchestratorAt?: number | null;
  position?: number | null;
  model?: string | null;
  worktree?: string | null;
  lastError?: string | null;
  resumeCommand?: string | null;
  lastSeenMs?: number | null;
  source?: ExpectedRowSource | null;
  nativeActivity: boolean;
  needsYou: boolean;
  statusKind?: string | null;
  statusText?: string | null;
  statusReason?: string | null;
  subagentCount?: number | null;
  subagentDone?: number | null;
  handle?: string | null;
}

export interface RailPage {
  totals: RailTotals;
  agents: string[];
  sessions: RailEntry[];
  next?: RailCursor | null;
  start?: number;
}

export interface RailArgs {
  providers: string[];
  locations: string[];
  statuses: string[];
  groupBy: RailGroupBy;
  sort: RailSort;
  dir: RailDir;
  folded: string[];
  filter: string | null;
  after: RailCursor | null;
  limit: number;
  anchor: string | null;
  above: number;
}

export interface RailChange {
  sessionId: string;
}

export type PresenceKind = 'needs_you' | 'working' | 'failed' | 'done' | 'unread' | 'idle';

export type RailListItem =
  | { kind: 'section'; key: string; foldKey: string; label: string; count: number; folded: boolean }
  | { kind: 'project'; key: string; foldKey: string; label: string; repoUrl: string; machines: string[]; count: number; folded: boolean }
  | { kind: 'session'; key: string; entry: RailEntry };

export const DEFAULT_RAIL_VIEW: RailView = {
  groupBy: { status: false, project: true },
  sort: 'recent',
  dir: 'desc'
};

export const EMPTY_RAIL_FILTERS: RailFilters = {
  provider: [],
  status: [],
  location: []
};

export function naturalDirForSort(sort: RailSort): RailDir {
  return sort === 'name' ? 'asc' : 'desc';
}

export function sortDirectionLabel(sort: RailSort, dir: RailDir): string {
  if (sort === 'name') return dir === 'asc' ? 'A to Z' : 'Z to A';
  return dir === 'desc' ? 'Newest first' : 'Oldest first';
}

export function normalizeRailView(raw: unknown): RailView {
  if (!raw || typeof raw !== 'object') return { ...DEFAULT_RAIL_VIEW, groupBy: { ...DEFAULT_RAIL_VIEW.groupBy } };
  const obj = raw as Record<string, unknown>;
  const gb = (obj.groupBy && typeof obj.groupBy === 'object' ? obj.groupBy : {}) as Record<string, unknown>;
  const sort: RailSort = obj.sort === 'name' ? 'name' : 'recent';
  const dir: RailDir = obj.dir === 'asc' || obj.dir === 'desc' ? obj.dir : naturalDirForSort(sort);
  return {
    groupBy: {
      status: typeof gb.status === 'boolean' ? gb.status : DEFAULT_RAIL_VIEW.groupBy.status,
      project: typeof gb.project === 'boolean' ? gb.project : DEFAULT_RAIL_VIEW.groupBy.project
    },
    sort,
    dir
  };
}

export function normalizeRailFilters(raw: unknown): RailFilters {
  if (!raw || typeof raw !== 'object') return { provider: [], status: [], location: [] };
  const obj = raw as Record<string, unknown>;
  const provider = Array.isArray(obj.provider)
    ? obj.provider.filter((v): v is string => typeof v === 'string' && v.length > 0)
    : [];
  const status = Array.isArray(obj.status)
    ? obj.status.filter((v): v is SessionMarkState => v === 'working' || v === 'done' || v === 'settled')
    : [];
  const location = Array.isArray(obj.location)
    ? obj.location.filter((v): v is 'local' | 'remote' => v === 'local' || v === 'remote')
    : [];
  return {
    provider: [...new Set(provider)],
    status: [...new Set(status)],
    location: [...new Set(location)]
  };
}

export function hasActiveFilters(filters: RailFilters): boolean {
  return filters.provider.length > 0 || filters.status.length > 0 || filters.location.length > 0;
}

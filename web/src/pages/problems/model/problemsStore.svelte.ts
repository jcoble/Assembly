/**
 * Svelte 5 runes state and pure grouping/sorting/filtering rules for the Problems panel.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/problems/problemsStore.svelte.ts`.
 */

export type ProblemSeverity = 'error' | 'warning' | 'info' | 'hint';

export interface RawProblemDiagnostic {
  path?: string | null;
  severity: ProblemSeverity;
  message: string;
  line: number;
  column: number;
  source?: string;
}

export interface ProblemRow {
  path: string;
  relativePath: string;
  fileName: string;
  severity: ProblemSeverity;
  message: string;
  line: number;
  column: number;
  source?: string;
}

export interface ProblemCounts {
  error: number;
  warning: number;
  info: number;
  hint: number;
  total: number;
}

export interface ProblemFileGroup {
  path: string;
  relativePath: string;
  fileName: string;
  rows: ProblemRow[];
  counts: ProblemCounts;
  worstSeverity: ProblemSeverity | null;
}

export type ProblemsSource = 'workspace' | 'open-files';

export type ProblemsEmptyKind =
  | 'not-loaded'
  | 'no-project'
  | 'desktop-only'
  | 'load-failed'
  | 'no-open-files'
  | 'nothing-reported-yet'
  | 'clean'
  | 'no-match';

export interface ProblemsSnapshot {
  activated: boolean;
  loading: boolean;
  root: string | null;
  rows: readonly ProblemRow[];
  filter: string;
  error: string | null;
  unavailableReason: string | null;
  source: ProblemsSource | null;
  filesConsidered: number;
}

export const problemsState = $state<{
  activated: boolean;
  root: string | null;
  rows: ProblemRow[];
  loading: boolean;
  error: string | null;
  unavailableReason: string | null;
  source: ProblemsSource | null;
  filesConsidered: number;
  filter: string;
  requestId: number;
  loadedAt: number | null;
}>({
  activated: false,
  root: null,
  rows: [],
  loading: false,
  error: null,
  unavailableReason: null,
  source: null,
  filesConsidered: 0,
  filter: '',
  requestId: 0,
  loadedAt: null
});

export function markProblemsActivated(): void {
  problemsState.activated = true;
}

export function setProblemsRoot(root: string | null): void {
  problemsState.root = root && root.trim().length > 0 ? root : null;
}

export function beginProblemsLoad(): number {
  problemsState.requestId += 1;
  problemsState.loading = true;
  problemsState.error = null;
  problemsState.unavailableReason = null;
  return problemsState.requestId;
}

export function isCurrentProblemsRequest(requestId: number): boolean {
  return problemsState.requestId === requestId;
}

export function applyProblems(
  requestId: number,
  rows: ProblemRow[],
  source: ProblemsSource,
  filesConsidered: number
): boolean {
  if (problemsState.requestId !== requestId) return false;
  problemsState.rows = rows;
  problemsState.source = source;
  problemsState.filesConsidered = filesConsidered;
  problemsState.loading = false;
  problemsState.error = null;
  problemsState.unavailableReason = null;
  problemsState.loadedAt = Date.now();
  return true;
}

export function failProblemsLoad(requestId: number, message: string): boolean {
  if (problemsState.requestId !== requestId) return false;
  problemsState.loading = false;
  problemsState.error = message;
  return true;
}

export function markProblemsUnavailable(requestId: number, reason: string): boolean {
  if (problemsState.requestId !== requestId) return false;
  problemsState.rows = [];
  problemsState.loading = false;
  problemsState.error = null;
  problemsState.unavailableReason = reason;
  return true;
}

export function setProblemsFilter(filter: string): void {
  problemsState.filter = filter;
}

export function resetProblems(): void {
  problemsState.activated = false;
  problemsState.root = null;
  problemsState.rows = [];
  problemsState.loading = false;
  problemsState.error = null;
  problemsState.unavailableReason = null;
  problemsState.source = null;
  problemsState.filesConsidered = 0;
  problemsState.filter = '';
  problemsState.requestId = 0;
  problemsState.loadedAt = null;
}

const SEVERITY_ORDER: ProblemSeverity[] = ['error', 'warning', 'info', 'hint'];

export function severityRank(severity: string): number {
  const rank = SEVERITY_ORDER.indexOf(severity as ProblemSeverity);
  return rank === -1 ? SEVERITY_ORDER.length : rank;
}

export function severityWord(severity: ProblemSeverity, count = 1): string {
  const singular =
    severity === 'error'
      ? 'error'
      : severity === 'warning'
        ? 'warning'
        : severity === 'info'
          ? 'note'
          : 'hint';
  return count === 1 ? singular : `${singular}s`;
}

export function fileNameOf(path: string): string {
  const parts = path.split('/').filter(Boolean);
  return parts[parts.length - 1] ?? path;
}

export function relativeToRoot(path: string, root: string | null): string {
  const base = (root ?? '').replace(/\/+$/, '');
  if (!base) return path;
  if (path === base) return fileNameOf(path);
  return path.startsWith(`${base}/`) ? path.slice(base.length + 1) : path;
}

function pathFromUri(value: string): string {
  if (!value.startsWith('file://')) return value;
  const withoutScheme = value.slice('file://'.length);
  try {
    return decodeURIComponent(withoutScheme);
  } catch {
    return withoutScheme;
  }
}

export function problemRowFromDiagnostic(
  diagnostic: RawProblemDiagnostic,
  root: string | null,
  fallbackPath?: string
): ProblemRow | null {
  const raw = (diagnostic.path ?? fallbackPath ?? '').trim();
  if (!raw) return null;
  const path = pathFromUri(raw);
  return {
    path,
    relativePath: relativeToRoot(path, root),
    fileName: fileNameOf(path),
    severity: diagnostic.severity,
    message: diagnostic.message,
    line: Math.max(1, diagnostic.line),
    column: Math.max(1, diagnostic.column),
    source: diagnostic.source
  };
}

export function problemRowKey(row: ProblemRow): string {
  return `${row.path}:${row.line}:${row.column}:${row.severity}:${row.message}`;
}

export function emptyProblemCounts(): ProblemCounts {
  return { error: 0, warning: 0, info: 0, hint: 0, total: 0 };
}

export function countProblems(rows: readonly ProblemRow[]): ProblemCounts {
  const counts = emptyProblemCounts();
  for (const row of rows) {
    if (row.severity === 'error') counts.error += 1;
    else if (row.severity === 'warning') counts.warning += 1;
    else if (row.severity === 'info') counts.info += 1;
    else if (row.severity === 'hint') counts.hint += 1;
    counts.total += 1;
  }
  return counts;
}

export function describeProblemCounts(counts: ProblemCounts): string {
  const parts: string[] = [];
  for (const severity of SEVERITY_ORDER) {
    const value = counts[severity];
    if (value > 0) parts.push(`${value} ${severityWord(severity, value)}`);
  }
  return parts.length === 0 ? 'No problems' : parts.join(', ');
}

export function worstSeverity(rows: readonly ProblemRow[]): ProblemSeverity | null {
  let worst: ProblemSeverity | null = null;
  for (const row of rows) {
    if (worst === null || severityRank(row.severity) < severityRank(worst)) worst = row.severity;
  }
  return worst;
}

export function sortProblemRows(rows: readonly ProblemRow[]): ProblemRow[] {
  return [...rows].sort((left, right) => {
    const bySeverity = severityRank(left.severity) - severityRank(right.severity);
    if (bySeverity !== 0) return bySeverity;
    if (left.line !== right.line) return left.line - right.line;
    return left.column - right.column;
  });
}

export function groupProblemsByFile(rows: readonly ProblemRow[]): ProblemFileGroup[] {
  const byPath = new Map<string, ProblemRow[]>();
  for (const row of rows) {
    const existing = byPath.get(row.path);
    if (existing) existing.push(row);
    else byPath.set(row.path, [row]);
  }

  const groups: ProblemFileGroup[] = [];
  for (const [path, fileRows] of byPath) {
    const sorted = sortProblemRows(fileRows);
    const first = sorted[0];
    groups.push({
      path,
      relativePath: first?.relativePath ?? path,
      fileName: first?.fileName ?? fileNameOf(path),
      rows: sorted,
      counts: countProblems(sorted),
      worstSeverity: worstSeverity(sorted)
    });
  }

  return groups.sort((left, right) => {
    const leftWorst = left.worstSeverity;
    const rightWorst = right.worstSeverity;
    const bySeverity = severityRank(leftWorst ?? 'hint') - severityRank(rightWorst ?? 'hint');
    if (bySeverity !== 0) return bySeverity;
    if (leftWorst && rightWorst && leftWorst === rightWorst) {
      const byCount = right.counts[rightWorst] - left.counts[leftWorst];
      if (byCount !== 0) return byCount;
    }
    return left.relativePath.localeCompare(right.relativePath);
  });
}

export function filterProblemRows(rows: readonly ProblemRow[], filter: string): ProblemRow[] {
  const needle = filter.trim().toLowerCase();
  if (!needle) return [...rows];
  return rows.filter((row) => {
    const words = [
      row.message,
      row.fileName,
      row.relativePath,
      row.path,
      row.source ?? '',
      severityWord(row.severity, 1),
      severityWord(row.severity, 2)
    ];
    return words.some((word) => word.toLowerCase().includes(needle));
  });
}

export function describeProblemsSource(
  source: ProblemsSource | null,
  filesConsidered: number
): string {
  if (source === 'workspace') {
    return 'These are every problem the language server has reported for this project.';
  }
  if (source === 'open-files') {
    const files = `${filesConsidered} ${filesConsidered === 1 ? 'file' : 'files'}`;
    return `This desktop app cannot list problems for a whole project yet, so these come from the ${files} you have open.`;
  }
  return '';
}

export function problemsEmptyKind(snapshot: ProblemsSnapshot): ProblemsEmptyKind | null {
  if (snapshot.rows.length > 0) {
    return filterProblemRows(snapshot.rows, snapshot.filter).length > 0 ? null : 'no-match';
  }
  if (!snapshot.activated) return 'not-loaded';
  if (snapshot.unavailableReason) return 'desktop-only';
  if (snapshot.error) return 'load-failed';
  if (!snapshot.root) return 'no-project';
  if (snapshot.source === 'open-files') {
    return snapshot.filesConsidered === 0 ? 'no-open-files' : 'clean';
  }
  if (snapshot.source === 'workspace') return 'nothing-reported-yet';
  return 'not-loaded';
}

export function describeProblemsEmptyState(
  kind: ProblemsEmptyKind,
  unavailableReason?: string | null
): { headline: string; hint: string } {
  switch (kind) {
    case 'not-loaded':
      return {
        headline: 'Nothing loaded yet',
        hint: 'Press Refresh to ask the language server what is wrong with this project.'
      };
    case 'no-project':
      return {
        headline: 'No project picked',
        hint: 'Pick a session on the left and its problems show up here.'
      };
    case 'desktop-only':
      return {
        headline: 'Diagnostics not yet available',
        hint:
          unavailableReason ??
          'Language-server workspace diagnostics are not yet wired on the .NET backend.'
      };
    case 'load-failed':
      return {
        headline: 'Could not read the problems',
        hint: 'The message above says what went wrong. Press Refresh to try again.'
      };
    case 'no-open-files':
      return {
        headline: 'No files to look at',
        hint: 'This desktop app can only report problems for files you have open, so open a file and refresh.'
      };
    case 'nothing-reported-yet':
      return {
        headline: 'No problems found',
        hint: 'Nothing has been reported for this project. If the language server is still starting, press Refresh in a moment.'
      };
    case 'clean':
      return {
        headline: 'No problems found',
        hint: 'The files you have open are clean.'
      };
    case 'no-match':
      return {
        headline: 'Nothing matches that',
        hint: 'Clear the filter box to see every problem again.'
      };
  }
}

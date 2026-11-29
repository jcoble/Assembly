import type { NotionQueryDto } from '@/shared/api';

/** The Tasks panel's search, filters and sort; every value its query reads. */
export interface NotionTasksView {
  search: string;
  filters: { status: string[]; priority: string[] };
  projectFilter: string;
  sortBy: 'taskNumber' | 'title';
  sortDirection: 'asc' | 'desc';
}

function uniqueStrings(value: unknown): string[] {
  if (!Array.isArray(value)) return [];
  return [...new Set(value.filter((entry): entry is string => typeof entry === 'string' && entry.length > 0))];
}

/** Converts a `.NET` `notion/view` `NotionQueryDto` into the UI view state. */
export function normalizeTasksView(value: unknown): NotionTasksView | null {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
  const view = value as Record<string, unknown>;
  const nestedFilters =
    view.filters && typeof view.filters === 'object' ? (view.filters as Record<string, unknown>) : null;
  const statuses = uniqueStrings(nestedFilters ? nestedFilters.status : view.statuses);
  const priorities = uniqueStrings(nestedFilters ? nestedFilters.priority : view.priorities);
  const rawProject =
    typeof view.projectId === 'string'
      ? view.projectId
      : typeof view.projectFilter === 'string'
        ? view.projectFilter
        : '';
  const rawSort = view.sort ?? view.sortBy;
  const rawDir = view.direction ?? view.sortDirection;
  return {
    search: typeof view.search === 'string' ? view.search : '',
    filters: { status: statuses, priority: priorities },
    projectFilter: rawProject,
    sortBy: rawSort === 'title' ? 'title' : 'taskNumber',
    sortDirection: rawDir === 'asc' ? 'asc' : 'desc'
  };
}

/** Converts UI view state to `.NET` `NotionQuery` wire payload (`sort: 'number' | 'title'`). */
export function toWireNotionQuery(
  view: NotionTasksView,
  paging: { offset?: number; limit?: number } = {}
): NotionQueryDto {
  return {
    offset: paging.offset ?? 0,
    limit: paging.limit ?? 25,
    search: view.search.trim() || null,
    projectId: view.projectFilter.trim() || null,
    statuses: [...view.filters.status],
    priorities: [...view.filters.priority],
    sort: view.sortBy === 'title' ? 'title' : 'number',
    direction: view.sortDirection === 'asc' ? 'asc' : 'desc'
  };
}

/** A session whose folder is a Notion project shows that project; any other keeps the saved one. */
export function projectToShow(sessionProject: string, savedProject: string): string {
  return sessionProject || savedProject;
}

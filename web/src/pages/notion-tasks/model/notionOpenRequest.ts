/**
 * Pure resolution for Notion task and page deep-link requests arriving from Chat (`openNotionTask`).
 * Opens matching tasks in the Notion Tasks panel and falls back to the in-app browser when Notion
 * is disconnected or the linked Notion page does not belong to the connected task database.
 * Kept free of runtime `@/` imports so unit tests run directly in Node.
 */

import type { NotionDetailPageDto, NotionTaskRefDto } from '@/shared/api';
import type { NotionTaskOpenRequest } from '@/shared/routing';
import type { NotionTaskRow, NotionTaskSettings } from './notionTasksModel.ts';
import {
  decorateNotionTaskTitle,
  hasLiteralTaskKeyPrefix,
  splitTaskTitle
} from './notionTitleCodec.ts';

const TASK_KEY_PATTERN = /^[A-Z]+-\d+$/i;
const COMPACT_NOTION_ID_PATTERN = /^[0-9a-f]{32}$/i;

const FALLBACK_TO_BROWSER_CODES = new Set([
  'notion_source_mismatch',
  'notion_http_403',
  'notion_http_404',
  'missing_token',
  'notion_unconfigured',
  'invalid_token',
  'notion_http_401'
]);

export interface NotionOpenRequestTransport {
  searchTasks: (query: string, signal: AbortSignal) => Promise<NotionTaskRow[]>;
  fetchDetailPage: (source: NotionTaskRefDto, signal: AbortSignal) => Promise<NotionDetailPageDto>;
}

export type NotionOpenResolution =
  | { kind: 'open-task'; task: NotionTaskRow }
  | { kind: 'open-browser'; url: string }
  | { kind: 'filter-search'; query: string }
  | { kind: 'show-setup' }
  | { kind: 'error'; cause: unknown }
  | { kind: 'noop' };

export function isNotionTaskKey(value: string): boolean {
  return TASK_KEY_PATTERN.test(value.trim());
}

export function compactNotionPageId(value: string): string | null {
  const compact = value.trim().replaceAll('-', '').toLowerCase();
  return COMPACT_NOTION_ID_PATTERN.test(compact) ? compact : null;
}

export function canonicalNotionPageId(compact: string): string {
  return `${compact.slice(0, 8)}-${compact.slice(8, 12)}-${compact.slice(12, 16)}-${compact.slice(16, 20)}-${compact.slice(20, 32)}`;
}

export function fallbackBrowserUrl(
  req: Pick<NotionTaskOpenRequest, 'taskId' | 'url'>
): string | null {
  const rawUrl = req.url?.trim() ?? '';
  if (/^https?:\/\//i.test(rawUrl)) return rawUrl;
  const compact = req.taskId ? compactNotionPageId(req.taskId) : null;
  return compact ? `https://www.notion.so/${compact}` : null;
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return value && typeof value === 'object' && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function richTextPlain(rich: unknown): string {
  if (!Array.isArray(rich)) return '';
  let out = '';
  for (const item of rich) {
    const obj = asRecord(item);
    if (!obj) continue;
    if (typeof obj.plain_text === 'string') {
      out += obj.plain_text;
      continue;
    }
    const text = asRecord(obj.text);
    if (text && typeof text.content === 'string') {
      out += text.content;
    }
  }
  return out;
}

function errorCode(cause: unknown): string {
  const candidate = cause as { code?: unknown } | null | undefined;
  return typeof candidate?.code === 'string' ? candidate.code : '';
}

function matchByKey(rows: readonly NotionTaskRow[], key: string): NotionTaskRow | null {
  const upper = key.toUpperCase();
  return (
    rows.find(
      (row) =>
        row.taskKey.toUpperCase() === upper ||
        splitTaskTitle(row.title).key.toUpperCase() === upper
    ) ?? null
  );
}

function matchByPageId(rows: readonly NotionTaskRow[], compactId: string): NotionTaskRow | null {
  return rows.find((row) => compactNotionPageId(row.sourceTaskId) === compactId) ?? null;
}

/** Builds a minimal `NotionTaskRow` seed from a fetched `notion/detail` first page so `NotionTaskViewer` can display it. */
export function taskRowFromDetailPage(
  source: NotionTaskRefDto,
  url: string | null,
  page: NotionDetailPageDto
): NotionTaskRow {
  let rawTitle = '';
  let taskKey = '';
  let status = '';
  let priority: string | null = null;

  for (const [name, entry] of Object.entries(page.properties ?? {})) {
    const prop = asRecord(entry);
    if (!prop || typeof prop.type !== 'string') continue;
    const type = prop.type;
    const payload = prop[type];
    if (type === 'title') {
      rawTitle = richTextPlain(payload).trim();
    } else if (type === 'unique_id') {
      const obj = asRecord(payload);
      if (obj && typeof obj.number === 'number') {
        const prefix = typeof obj.prefix === 'string' ? obj.prefix : '';
        taskKey = prefix ? `${prefix}-${obj.number}` : String(obj.number);
      }
    } else if (type === 'status') {
      const obj = asRecord(payload);
      if (obj && typeof obj.name === 'string') status = obj.name;
    } else if (type === 'select' && name.trim().toLowerCase() === 'priority') {
      const obj = asRecord(payload);
      if (obj && typeof obj.name === 'string' && obj.name) priority = obj.name;
    }
  }

  const titleHasKeyPrefix = hasLiteralTaskKeyPrefix(rawTitle);
  const displayTitle = decorateNotionTaskTitle(rawTitle || taskKey || 'Notion task', taskKey);
  const compact = compactNotionPageId(source.pageId) ?? source.pageId.replaceAll('-', '');

  return {
    sourceId: source.dataSourceId,
    sourceTaskId: source.pageId,
    taskKey,
    title: displayTitle,
    titleHasKeyPrefix,
    projectId: '',
    project: '',
    status,
    priority,
    assignee: null,
    dueDate: null,
    sourceUrl: url || `https://www.notion.so/${compact}`,
    fetchedAtMs: Date.now()
  };
}

export async function resolveNotionOpenRequest(
  req: Pick<NotionTaskOpenRequest, 'taskId' | 'url'>,
  state: {
    tasks: readonly NotionTaskRow[];
    settings: NotionTaskSettings | null;
  },
  transport: NotionOpenRequestTransport,
  signal: AbortSignal
): Promise<NotionOpenResolution> {
  const rawId = req.taskId?.trim() ?? '';
  const taskKey = isNotionTaskKey(rawId) ? rawId.toUpperCase() : null;
  const compactId = !taskKey && rawId ? compactNotionPageId(rawId) : null;
  const browserUrl = fallbackBrowserUrl(req);

  if (taskKey) {
    const loaded = matchByKey(state.tasks, taskKey);
    if (loaded) return { kind: 'open-task', task: loaded };
  }
  if (compactId) {
    const loaded = matchByPageId(state.tasks, compactId);
    if (loaded) return { kind: 'open-task', task: loaded };
  }

  const connected = Boolean(state.settings?.hasToken && state.settings?.dataSourceId);
  if (!connected) {
    if (browserUrl) return { kind: 'open-browser', url: browserUrl };
    return { kind: 'show-setup' };
  }

  if (taskKey) {
    const matches = await transport.searchTasks(taskKey, signal);
    if (signal.aborted) return { kind: 'noop' };
    const matched = matchByKey(matches, taskKey);
    if (matched) return { kind: 'open-task', task: matched };
    if (browserUrl) return { kind: 'open-browser', url: browserUrl };
    return { kind: 'filter-search', query: taskKey };
  }

  if (compactId) {
    const source: NotionTaskRefDto = {
      dataSourceId: state.settings!.dataSourceId,
      pageId: canonicalNotionPageId(compactId)
    };
    try {
      const detail = await transport.fetchDetailPage(source, signal);
      if (signal.aborted) return { kind: 'noop' };
      return { kind: 'open-task', task: taskRowFromDetailPage(source, browserUrl, detail) };
    } catch (cause) {
      if (signal.aborted) throw cause;
      const code = errorCode(cause);
      if (code === 'cancelled') throw cause;
      if (browserUrl && FALLBACK_TO_BROWSER_CODES.has(code)) {
        return { kind: 'open-browser', url: browserUrl };
      }
      return { kind: 'error', cause };
    }
  }

  if (browserUrl) return { kind: 'open-browser', url: browserUrl };
  return { kind: 'noop' };
}

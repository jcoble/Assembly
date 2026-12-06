// Notion MCP PreToolUse guard: validates Tasks DB writes and tracks pending
// [TSK-XXXX] - <Title> stamp and body-population follow-ups in agy-guard-state.
import { readGuardState, updateGuardState } from './agy-guard-state.ts';

export interface NotionGuardDecision {
  decision: 'allow' | 'deny';
  reason?: string;
}

export interface NotionGuardOptions {
  conversationId?: string;
  stateDir?: string;
}

const TASKS_DB_IDS = [
  '6950f6d379d04821b59fa2a813d43e78',
  'f62084c03d3345608fcede2834807ca3'
];
export const TASK_TITLE_STAMP_RE = /^\[TSK-\d+\]\s+-\s+\S/;

function unwrapJsonValue(value: unknown, depth = 0): unknown {
  if (depth >= 2 || typeof value !== 'string') return value;
  const trimmed = value.trim();
  if (
    (trimmed.startsWith('{') && trimmed.endsWith('}')) ||
    (trimmed.startsWith('[') && trimmed.endsWith(']')) ||
    (trimmed.startsWith('"') && trimmed.endsWith('"'))
  ) {
    try {
      return unwrapJsonValue(JSON.parse(trimmed), depth + 1);
    } catch {
      return value;
    }
  }
  return value;
}

function unwrapString(value: unknown): string {
  const unwrapped = unwrapJsonValue(value);
  return typeof unwrapped === 'string' ? unwrapped.trim() : '';
}

function unwrapRecord(value: unknown): Record<string, unknown> | null {
  const unwrapped = unwrapJsonValue(value);
  return unwrapped && typeof unwrapped === 'object' && !Array.isArray(unwrapped)
    ? (unwrapped as Record<string, unknown>)
    : null;
}

function unwrapArray(value: unknown): unknown[] | null {
  const unwrapped = unwrapJsonValue(value);
  return Array.isArray(unwrapped) ? unwrapped : null;
}

function containsTasksDbId(raw: unknown): boolean {
  const s = unwrapString(raw);
  if (!s) return false;
  const compact = s.toLowerCase().replace(/-/g, '');
  return TASKS_DB_IDS.some((id) => compact.includes(id));
}

function isTasksDbParent(parent: unknown): boolean {
  if (containsTasksDbId(parent)) return true;
  const obj = unwrapRecord(parent);
  if (!obj) return false;
  return (
    containsTasksDbId(obj.database_id) ||
    containsTasksDbId(obj.data_source_id) ||
    containsTasksDbId(obj.collection_id) ||
    containsTasksDbId(obj.id)
  );
}

function findProp(props: Record<string, unknown>, names: string[]): unknown {
  const keys = Object.keys(props);
  for (const target of names) {
    for (const key of keys) {
      if (key.toLowerCase() === target) return props[key];
    }
  }
  return undefined;
}

function extractRichText(items: unknown): string {
  const arr = unwrapArray(items);
  if (!arr) return '';
  return arr
    .map((item) => {
      const rec = unwrapRecord(item);
      if (!rec) return typeof item === 'string' ? item : '';
      const textObj = unwrapRecord(rec.text);
      if (textObj && typeof textObj.content === 'string') return textObj.content;
      if (typeof rec.plain_text === 'string') return rec.plain_text;
      if (typeof rec.content === 'string') return rec.content;
      return '';
    })
    .join('');
}

function extractTitle(props: Record<string, unknown> | null): string {
  if (!props) return '';
  // Notion Tasks DB exposes the title property under "" (empty key) in notion-create-pages/notion-update-page.
  const raw = findProp(props, ['name', 'title', '']);
  if (raw === undefined || raw === null) return '';
  if (typeof raw === 'string') return raw;
  const rec = unwrapRecord(raw);
  if (rec) {
    if ('title' in rec) return extractRichText(rec.title);
    if ('rich_text' in rec) return extractRichText(rec.rich_text);
  }
  return extractRichText(raw);
}

function extractStatus(props: Record<string, unknown> | null): string {
  if (!props) return '';
  const raw = findProp(props, ['status']);
  if (raw === undefined || raw === null) return '';
  if (typeof raw === 'string') return raw;
  const rec = unwrapRecord(raw);
  if (!rec) return '';
  const select = unwrapRecord(rec.select);
  if (select && typeof select.name === 'string') return select.name;
  const status = unwrapRecord(rec.status);
  if (status && typeof status.name === 'string') return status.name;
  if (typeof rec.name === 'string') return rec.name;
  return '';
}

function hasProjectRelation(props: Record<string, unknown> | null): boolean {
  if (!props) return false;
  const raw = findProp(props, ['project']);
  if (raw === undefined || raw === null) return false;
  const unwrapped = unwrapJsonValue(raw);
  if (typeof unwrapped === 'string') return unwrapped.trim().length > 0;
  if (Array.isArray(unwrapped)) {
    return unwrapped.some((item) => {
      if (typeof item === 'string') return item.trim().length > 0;
      const rec = unwrapRecord(item);
      return Boolean(rec && typeof rec.id === 'string' && rec.id.trim().length > 0);
    });
  }
  const rec = unwrapRecord(unwrapped);
  if (rec && 'relation' in rec) {
    const rel = unwrapArray(rec.relation);
    return Boolean(
      rel &&
        rel.some((item) => {
          if (typeof item === 'string') return item.trim().length > 0;
          const entry = unwrapRecord(item);
          return Boolean(entry && typeof entry.id === 'string' && entry.id.trim().length > 0);
        })
    );
  }
  return false;
}

function isInvalidTodoStatus(status: string): boolean {
  return status.trim().toLowerCase() === 'todo';
}

function markPending(
  options: NotionGuardOptions,
  patch: { pendingTaskStamp?: boolean; pendingTaskBody?: boolean }
): void {
  const conversationId = options.conversationId?.trim();
  if (!conversationId) return;
  if (!patch.pendingTaskStamp && !patch.pendingTaskBody) return;
  updateGuardState(
    conversationId,
    (prev) => ({
      ...prev,
      ...(patch.pendingTaskStamp ? { pendingTaskStamp: true } : {}),
      ...(patch.pendingTaskBody ? { pendingTaskBody: true } : {}),
      createdTaskAt: new Date().toISOString()
    }),
    options.stateDir
  );
}

function clearPending(
  options: NotionGuardOptions,
  clear: { stamp?: boolean; body?: boolean }
): void {
  const conversationId = options.conversationId?.trim();
  if (!conversationId) return;
  const current = readGuardState(conversationId, options.stateDir);
  const willClearStamp = Boolean(clear.stamp && current.pendingTaskStamp);
  const willClearBody = Boolean(clear.body && current.pendingTaskBody);
  if (!willClearStamp && !willClearBody) return;
  updateGuardState(
    conversationId,
    (prev) => ({
      ...prev,
      ...(willClearStamp ? { pendingTaskStamp: false } : {}),
      ...(willClearBody ? { pendingTaskBody: false } : {})
    }),
    options.stateDir
  );
}

export function checkNotionMcpTool(
  toolArgs: Record<string, unknown>,
  options: NotionGuardOptions = {}
): NotionGuardDecision {
  const serverName = unwrapString(toolArgs.ServerName ?? toolArgs.serverName ?? toolArgs.server_name);
  const toolName = unwrapString(toolArgs.ToolName ?? toolArgs.toolName ?? toolArgs.tool_name);
  const mcpArgs = unwrapRecord(toolArgs.Arguments ?? toolArgs.arguments) ?? {};

  const isNotionServer =
    serverName === '' ||
    serverName.toLowerCase() === 'notion' ||
    serverName.toLowerCase().startsWith('notion_');
  if (!isNotionServer) return { decision: 'allow' };

  if (toolName === 'API-post-page') {
    if (!isTasksDbParent(mcpArgs.parent)) return { decision: 'allow' };
    const props = unwrapRecord(mcpArgs.properties);
    const status = extractStatus(props);
    if (isInvalidTodoStatus(status)) {
      return {
        decision: 'deny',
        reason: 'Blocked: Notion Tasks Status cannot be "Todo" — use "To Do" (with a space) or "Doing".'
      };
    }
    if (!hasProjectRelation(props)) {
      return {
        decision: 'deny',
        reason: 'Blocked: Notion Tasks page must set a non-empty Project relation (e.g., Assembly).'
      };
    }
    // Do NOT deny empty children on API-post-page: rich Markdown tasks populate body via API-update-page-markdown.
    const title = extractTitle(props).trim();
    const children = unwrapArray(mcpArgs.children);
    const needsStamp = !TASK_TITLE_STAMP_RE.test(title);
    const needsBody = !children || children.length === 0;
    markPending(options, { pendingTaskStamp: needsStamp, pendingTaskBody: needsBody });
    return { decision: 'allow' };
  }

  if (toolName === 'notion-create-pages') {
    if (!isTasksDbParent(mcpArgs.parent)) return { decision: 'allow' };
    const pages = unwrapArray(mcpArgs.pages);
    if (!pages || pages.length === 0) {
      return {
        decision: 'deny',
        reason: 'Blocked: notion-create-pages targeting Tasks DB requires at least one page entry.'
      };
    }
    let anyNeedsStamp = false;
    for (const rawPage of pages) {
      const page = unwrapRecord(rawPage);
      if (!page) {
        return { decision: 'deny', reason: 'Blocked: invalid page entry in notion-create-pages.' };
      }
      const props = unwrapRecord(page.properties);
      const status = extractStatus(props);
      if (isInvalidTodoStatus(status)) {
        return {
          decision: 'deny',
          reason: 'Blocked: Notion Tasks Status cannot be "Todo" — use "To Do" (with a space) or "Doing".'
        };
      }
      if (!hasProjectRelation(props)) {
        return {
          decision: 'deny',
          reason: 'Blocked: Notion Tasks page must set a non-empty Project relation (e.g., Assembly).'
        };
      }
      const content = typeof page.content === 'string' ? page.content.trim() : '';
      if (!content) {
        return {
          decision: 'deny',
          reason: 'Blocked: notion-create-pages targeting Tasks DB must include non-empty body `content`.'
        };
      }
      const title = extractTitle(props).trim();
      if (!TASK_TITLE_STAMP_RE.test(title)) anyNeedsStamp = true;
    }
    if (anyNeedsStamp) markPending(options, { pendingTaskStamp: true });
    return { decision: 'allow' };
  }

  if (toolName === 'API-patch-page') {
    const props = unwrapRecord(mcpArgs.properties);
    if (isInvalidTodoStatus(extractStatus(props))) {
      return {
        decision: 'deny',
        reason: 'Blocked: Notion Tasks Status cannot be "Todo" — use "To Do" (with a space) or "Doing".'
      };
    }
    const title = extractTitle(props).trim();
    if (title && TASK_TITLE_STAMP_RE.test(title)) {
      clearPending(options, { stamp: true });
    }
    return { decision: 'allow' };
  }

  if (toolName === 'notion-update-page') {
    const data = unwrapRecord(mcpArgs.data) ?? mcpArgs;
    const props = unwrapRecord(data.properties);
    if (isInvalidTodoStatus(extractStatus(props))) {
      return {
        decision: 'deny',
        reason: 'Blocked: Notion Tasks Status cannot be "Todo" — use "To Do" (with a space) or "Doing".'
      };
    }
    const title = extractTitle(props).trim();
    const command = unwrapString(data.command);
    const hasContentUpdate =
      command === 'update_content' ||
      command === 'replace_content' ||
      command === 'insert_content' ||
      (typeof data.content === 'string' && data.content.trim().length > 0) ||
      (typeof data.new_str === 'string' && data.new_str.trim().length > 0) ||
      Boolean(unwrapArray(data.content_updates)?.length);

    clearPending(options, {
      stamp: Boolean(title && TASK_TITLE_STAMP_RE.test(title)),
      body: hasContentUpdate
    });
    return { decision: 'allow' };
  }

  if (toolName === 'API-update-page-markdown') {
    clearPending(options, { body: true });
    return { decision: 'allow' };
  }

  if (toolName === 'API-patch-block-children') {
    const children = unwrapArray(mcpArgs.children);
    if (children && children.length > 0) {
      clearPending(options, { body: true });
    }
    return { decision: 'allow' };
  }

  return { decision: 'allow' };
}

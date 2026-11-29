import type {
  NotionProjectOptionDto,
  NotionSettingsViewDto,
  NotionTaskPageDto,
  NotionTaskRefDto,
  NotionTaskRowDto
} from '@/shared/api';
import { SocketCallError } from '@/shared/api';
import type { ChipTone } from '@/shared/ui/chip';

export interface NotionTaskSettings {
  dataSourceId: string;
  hasToken: boolean;
  generation: number;
  state: string;
  error: string | null;
}

export interface NotionTaskRow {
  sourceId: string;
  sourceTaskId: string;
  taskKey: string;
  title: string;
  projectId: string;
  project: string;
  status: string;
  priority: string | null;
  assignee: string | null;
  dueDate: string | null;
  sourceUrl: string;
  fetchedAtMs: number;
}

export interface NotionTaskPage {
  tasks: NotionTaskRow[];
  projects: NotionProjectOptionDto[];
  statuses: string[];
  priorities: string[];
  hasMore: boolean;
  truncated: boolean;
  fetchedMs: number;
  generation: number;
  revision: number;
}

export function mapNotionSettings(dto: NotionSettingsViewDto): NotionTaskSettings {
  return {
    dataSourceId: dto.dataSourceId ?? '',
    hasToken: Boolean(dto.hasToken),
    generation: Number(dto.generation ?? 0),
    state: dto.state ?? 'unconfigured',
    error: dto.error ?? null
  };
}

export function mapNotionTaskRow(dto: NotionTaskRowDto): NotionTaskRow {
  const rawTitle = dto.title ?? '';
  const hasPrefix = /^\[([A-Z]+-\d+)\]\s*/.test(rawTitle);
  const title = dto.taskKey && !hasPrefix ? `[${dto.taskKey}] ${rawTitle}` : rawTitle;
  return {
    sourceId: dto.sourceId,
    sourceTaskId: dto.pageId,
    taskKey: dto.taskKey ?? '',
    title,
    projectId: dto.projectId ?? '',
    project: dto.projectTitle ?? '',
    status: dto.status ?? '',
    priority: dto.priority ? dto.priority : null,
    assignee: dto.assignee ? dto.assignee : null,
    dueDate: dto.due ?? null,
    sourceUrl: dto.url ?? '',
    fetchedAtMs: Number(dto.fetchedMs ?? 0)
  };
}

export function mapNotionTaskPage(dto: NotionTaskPageDto): NotionTaskPage {
  return {
    tasks: (dto.rows ?? []).map(mapNotionTaskRow),
    projects: dto.projects ?? [],
    statuses: dto.statuses ?? [],
    priorities: dto.priorities ?? [],
    hasMore: Boolean(dto.hasMore),
    truncated: Boolean(dto.truncated),
    fetchedMs: Number(dto.fetchedMs ?? 0),
    generation: Number(dto.generation ?? 0),
    revision: Number(dto.revision ?? 0)
  };
}

export function taskRefForRow(task: Pick<NotionTaskRow, 'sourceId' | 'sourceTaskId'>): NotionTaskRefDto {
  return {
    dataSourceId: task.sourceId,
    pageId: task.sourceTaskId
  };
}

export function taskStatusTone(status: string): ChipTone {
  switch (status.trim().toLowerCase()) {
    case 'done':
    case 'complete':
    case 'completed':
      return 'good';
    case 'doing':
    case 'in progress':
    case 'working':
      return 'live';
    case 'blocked':
      return 'bad';
    case 'todo':
    case 'to do':
    case 'not started':
      return 'attention';
    default:
      return 'neutral';
  }
}

export function taskPriorityTone(priority: string): ChipTone {
  switch (priority.trim().toLowerCase()) {
    case 'high':
      return 'bad';
    case 'medium':
      return 'attention';
    default:
      return 'neutral';
  }
}

/** A title that starts with its task key, like "[TSK-12] Fix login", shows the key apart. */
export function splitTaskTitle(title: string): { key: string; text: string } {
  const match = /^\[([A-Z]+-\d+)\]\s*/.exec(title);
  return match ? { key: match[1], text: title.slice(match[0].length) } : { key: '', text: title };
}

export function isNotionTokenFailure(code: string): boolean {
  return code === 'invalid_token' || code === 'missing_token' || code === 'notion_http_401';
}

export function notionErrorText(cause: unknown): string {
  const code = cause instanceof SocketCallError ? cause.code : '';
  const raw = code || (cause instanceof Error ? cause.message : String(cause));
  switch (raw) {
    case 'invalid_token':
    case 'notion_http_401':
      return 'Notion turned down the saved sign-in. Connect again to keep working.';
    case 'missing_token':
    case 'notion_unconfigured':
      return "Notion isn't connected yet.";
    case 'invalid_notion_id':
      return "That isn't a valid Notion data source ID.";
    case 'ambiguous_data_source':
      return 'This workspace has more than one task database, or none Assembly can read. Enter the data source ID to use.';
    case 'notion_changed':
      return "This task changed in Notion. It's been read again, so try once more.";
    case 'notion_transport':
    case 'oauth_transport':
    case 'disconnected':
      return "Assembly couldn't reach Notion.";
    case 'notion_http_429':
      return 'Notion asked Assembly to slow down. Try again shortly.';
    case 'notion_http_403':
    case 'notion_http_404':
      return "Notion says this connection can't read that page.";
    case 'notion_source_mismatch':
      return "That page isn't in the connected task database.";
    case 'notion_too_large':
      return "That's too large to read or save here.";
    case 'notion_connection_changed':
      return 'The Notion connection changed. Try again.';
    case 'notion_busy':
      return 'Another Notion connection change is already running.';
    case 'stale_oauth':
      return 'That Notion sign-in attempt expired. Start connecting again.';
    case 'unsupported_image_type':
      return 'Unsupported image format. Use PNG, JPEG, GIF, or WebP.';
    case 'image_too_large':
      return 'Image is too large (20 MB maximum).';
    case 'cancelled':
      return 'The call was cancelled.';
    default:
      return cause instanceof Error && cause.message ? cause.message : `Notion reported a problem: ${raw}`;
  }
}

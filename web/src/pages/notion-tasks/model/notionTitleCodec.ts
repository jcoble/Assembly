/**
 * Pure Notion task title decoration and edit-payload codec.
 * Keeps display-only `[TSK-123]` prefixes separate from raw Notion title writes.
 */

const LITERAL_TASK_KEY_PREFIX = /^\[([A-Z]+-\d+)\]\s*/;

export interface NotionTitleTarget {
  title: string;
  taskKey: string;
  titleHasKeyPrefix: boolean;
}

export interface NotionTitleUpdatePlan {
  /** Exact title string written to Notion via `notion/property` (`property: "title"`). */
  wireTitle: string;
  /** Decorated display title patched onto the local `NotionTaskRow` until cache reloads. */
  displayTitle: string;
  /** Whether the written Notion title itself starts with a literal `[KEY] ` prefix. */
  titleHasKeyPrefix: boolean;
}

export function hasLiteralTaskKeyPrefix(rawTitle: string): boolean {
  return LITERAL_TASK_KEY_PREFIX.test(rawTitle);
}

export function decorateNotionTaskTitle(rawTitle: string, taskKey: string): string {
  return taskKey && !hasLiteralTaskKeyPrefix(rawTitle) ? `[${taskKey}] ${rawTitle}` : rawTitle;
}

/** A title that starts with its task key, like "[TSK-12] Fix login", shows the key apart. */
export function splitTaskTitle(title: string): { key: string; text: string } {
  const match = LITERAL_TASK_KEY_PREFIX.exec(title);
  return match ? { key: match[1], text: title.slice(match[0].length) } : { key: '', text: title };
}

/**
 * Computes the Notion `title` property write and local row display patch from user input.
 */
export function buildNotionTitleUpdate(
  task: NotionTitleTarget,
  rawInput: string
): NotionTitleUpdatePlan | null {
  const text = rawInput.replace(/\s+/g, ' ').trim();
  const current = splitTaskTitle(task.title);
  if (!text || text === current.text) return null;
  const wireTitle =
    task.titleHasKeyPrefix && current.key && !hasLiteralTaskKeyPrefix(text)
      ? `[${current.key}] ${text}`
      : text;
  const displayKey = current.key || task.taskKey;
  const displayTitle =
    displayKey && !hasLiteralTaskKeyPrefix(text) ? `[${displayKey}] ${text}` : text;
  return {
    wireTitle,
    displayTitle,
    titleHasKeyPrefix: hasLiteralTaskKeyPrefix(wireTitle)
  };
}

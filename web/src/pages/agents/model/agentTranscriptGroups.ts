/**
 * agentTranscriptGroups.ts — pure grouping and formatting of sub-agent transcript
 * entries into chat bubbles, collapsible tool-call activity groups, markdown
 * replies, and error banners.
 *
 * PURE: no DOM, no Svelte, no socket side effects.
 */
import type { ChildTranscriptEntryDto } from '../api/agentsSocket.ts';

export type ToolCategory = 'command' | 'read' | 'edit' | 'search' | 'web' | 'other';

export interface TranscriptToolItem {
  seq: number;
  name: string;
  category: ToolCategory;
  state: string;
  summary: string;
  command: string | null;
  durationMs: number | null;
  createdAtMs: number;
}

export type AgentTranscriptItem =
  | {
      kind: 'user';
      key: string;
      seq: number;
      text: string;
      createdAtMs: number;
    }
  | {
      kind: 'assistant';
      key: string;
      seq: number;
      text: string;
      createdAtMs: number;
    }
  | {
      kind: 'tool-group';
      key: string;
      firstSeq: number;
      lastSeq: number;
      summaryLabel: string;
      durationLabel: string | null;
      running: boolean;
      failedCount: number;
      items: TranscriptToolItem[];
      startedAtMs: number;
      endedAtMs: number;
    }
  | {
      kind: 'error';
      key: string;
      seq: number;
      text: string;
      createdAtMs: number;
    }
  | {
      kind: 'status';
      key: string;
      seq: number;
      text: string;
      state: string | null;
      createdAtMs: number;
    };

const RUNNING_STATES = new Set(['started', 'running', 'in_progress', 'in-progress', 'pending']);
const FAILED_STATES = new Set(['failed', 'error', 'errored']);

export function classifyToolCategory(
  toolKind: string | null | undefined,
  toolName: string | null | undefined
): ToolCategory {
  const kind = (toolKind ?? '').trim().toLowerCase();
  if (kind === 'execute') return 'command';
  if (kind === 'read') return 'read';
  if (kind === 'edit' || kind === 'delete' || kind === 'move') return 'edit';
  if (kind === 'search') return 'search';
  if (kind === 'fetch') return 'web';

  const name = (toolName ?? '').trim().toLowerCase();
  if (/(bash|shell|exec|command|terminal|sh\b)/.test(name)) return 'command';
  if (/(edit|write|patch|create_file|delete|move|rename|str_replace)/.test(name)) return 'edit';
  if (/(read|view|open_file|cat|list_dir|ls\b)/.test(name)) return 'read';
  if (/(grep|glob|search|find|ripgrep|rg\b)/.test(name)) return 'search';
  if (/(fetch|web|http|browser|curl)/.test(name)) return 'web';
  return 'other';
}

export function formatTranscriptDuration(ms: number | null | undefined): string | null {
  if (typeof ms !== 'number' || !Number.isFinite(ms) || ms < 1000) return null;
  const totalSeconds = Math.round(ms / 1000);
  if (totalSeconds < 60) return `${totalSeconds}s`;
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;
  if (hours > 0) {
    return minutes > 0 ? `${hours}h ${minutes}m` : `${hours}h`;
  }
  return seconds > 0 ? `${minutes}m ${seconds}s` : `${minutes}m`;
}

function summarizeToolCounts(items: readonly TranscriptToolItem[]): string[] {
  let commands = 0;
  let edits = 0;
  let reads = 0;
  let searches = 0;
  let webCalls = 0;
  let other = 0;

  for (const item of items) {
    switch (item.category) {
      case 'command':
        commands += 1;
        break;
      case 'edit':
        edits += 1;
        break;
      case 'read':
        reads += 1;
        break;
      case 'search':
        searches += 1;
        break;
      case 'web':
        webCalls += 1;
        break;
      default:
        other += 1;
        break;
    }
  }

  const parts: string[] = [];
  if (commands > 0) parts.push(`Ran ${commands} ${commands === 1 ? 'command' : 'commands'}`);
  if (edits > 0) parts.push(`Edited ${edits} ${edits === 1 ? 'file' : 'files'}`);
  if (reads > 0) parts.push(`Read ${reads} ${reads === 1 ? 'file' : 'files'}`);
  if (searches > 0) parts.push(`${searches} ${searches === 1 ? 'search' : 'searches'}`);
  if (webCalls > 0) parts.push(`${webCalls} web ${webCalls === 1 ? 'call' : 'calls'}`);
  if (other > 0) parts.push(`${other} ${other === 1 ? 'tool call' : 'tool calls'}`);
  return parts;
}

function buildToolGroup(items: TranscriptToolItem[]): Extract<AgentTranscriptItem, { kind: 'tool-group' }> {
  const first = items[0];
  const last = items[items.length - 1];

  let minTs = Number.POSITIVE_INFINITY;
  let maxTs = 0;
  let summedDurationMs = 0;
  let running = false;
  let failedCount = 0;

  for (const item of items) {
    const state = item.state.trim().toLowerCase();
    if (RUNNING_STATES.has(state)) running = true;
    if (FAILED_STATES.has(state)) failedCount += 1;
    if (item.createdAtMs > 0) {
      if (item.createdAtMs < minTs) minTs = item.createdAtMs;
      if (item.createdAtMs > maxTs) maxTs = item.createdAtMs;
    }
    if (typeof item.durationMs === 'number' && Number.isFinite(item.durationMs) && item.durationMs > 0) {
      summedDurationMs += item.durationMs;
    }
  }

  const startedAtMs = Number.isFinite(minTs) ? minTs : 0;
  const endedAtMs = maxTs;
  const spanMs = startedAtMs > 0 && endedAtMs > startedAtMs ? endedAtMs - startedAtMs : 0;
  const effectiveDurationMs = Math.max(spanMs, summedDurationMs);
  const durationLabel = formatTranscriptDuration(effectiveDurationMs);

  const parts: string[] = [];
  if (durationLabel) {
    parts.push(`${running ? 'Working' : 'Worked'} for ${durationLabel}`);
  } else if (running) {
    parts.push('Working');
  }
  parts.push(...summarizeToolCounts(items));

  return {
    kind: 'tool-group',
    key: `tools:${first.seq}-${last.seq}`,
    firstSeq: first.seq,
    lastSeq: last.seq,
    summaryLabel: parts.join(' · '),
    durationLabel,
    running,
    failedCount,
    items,
    startedAtMs,
    endedAtMs
  };
}

/**
 * Collapses raw `ChildTranscriptEntryDto[]` rows into display items:
 * user prompt bubbles, collapsible tool-run groups, assistant markdown replies,
 * error banners, and status cards.
 */
export function groupAgentTranscriptEntries(
  entries: readonly ChildTranscriptEntryDto[]
): AgentTranscriptItem[] {
  const result: AgentTranscriptItem[] = [];
  let pendingTools: TranscriptToolItem[] = [];

  const flushTools = (): void => {
    if (pendingTools.length === 0) return;
    result.push(buildToolGroup(pendingTools));
    pendingTools = [];
  };

  for (const entry of entries) {
    const role = (entry.role || '').trim().toLowerCase();
    if (role === 'tool') {
      const name = (entry.toolName ?? '').trim() || 'Tool';
      const category = classifyToolCategory(entry.toolKind, name);
      const command = entry.command?.trim() || (category === 'command' && entry.text.trim() !== name ? entry.text.trim() : null);
      pendingTools.push({
        seq: entry.seq,
        name,
        category,
        state: (entry.toolState ?? 'completed').trim() || 'completed',
        summary: entry.text.trim() || name,
        command,
        durationMs: typeof entry.durationMs === 'number' && entry.durationMs > 0 ? entry.durationMs : null,
        createdAtMs: entry.createdAtMs
      });
      continue;
    }

    flushTools();

    if (role === 'user') {
      if (entry.text.trim()) {
        result.push({
          kind: 'user',
          key: `user:${entry.seq}`,
          seq: entry.seq,
          text: entry.text,
          createdAtMs: entry.createdAtMs
        });
      }
      continue;
    }

    if (role === 'error') {
      if (entry.text.trim()) {
        result.push({
          kind: 'error',
          key: `error:${entry.seq}`,
          seq: entry.seq,
          text: entry.text,
          createdAtMs: entry.createdAtMs
        });
      }
      continue;
    }

    if (role === 'status' || role === 'system') {
      if (entry.text.trim()) {
        result.push({
          kind: 'status',
          key: `status:${entry.seq}`,
          seq: entry.seq,
          text: entry.text,
          state: entry.toolState ?? null,
          createdAtMs: entry.createdAtMs
        });
      }
      continue;
    }

    if (entry.text.trim()) {
      result.push({
        kind: 'assistant',
        key: `assistant:${entry.seq}`,
        seq: entry.seq,
        text: entry.text,
        createdAtMs: entry.createdAtMs
      });
    }
  }

  flushTools();
  return result;
}

/**
 * Merges an older page of entries ahead of existing entries, deduplicating by `seq`
 * and preserving ascending sequence order.
 */
export function mergeTranscriptEntries(
  older: readonly ChildTranscriptEntryDto[],
  newer: readonly ChildTranscriptEntryDto[]
): ChildTranscriptEntryDto[] {
  const bySeq = new Map<number, ChildTranscriptEntryDto>();
  for (const entry of older) bySeq.set(entry.seq, entry);
  for (const entry of newer) bySeq.set(entry.seq, entry);
  return [...bySeq.values()].sort((left, right) => left.seq - right.seq);
}

/**
 * Returns true when a transcript entry represents immutable completed history that can
 * safely be retained ahead of an advancing live window (excludes in-flight tools and
 * open streaming deltas).
 */
export function isImmutableTranscriptEntry(entry: ChildTranscriptEntryDto): boolean {
  const state = (entry.toolState ?? '').trim().toLowerCase();
  return !RUNNING_STATES.has(state) && state !== 'streaming';
}

/**
 * When the user has explicitly loaded earlier history (`loadedOlder.length > 0`) and the
 * rolling latest-page window shifts forward (for example `201..400` -> `202..401`), promotes
 * any already-visible immutable entries from `previousEntries` with `seq < nextLive[0].seq`
 * into `loadedOlder` so they are never dropped between the older pages and the live tail.
 * When no earlier history has been loaded, returns `loadedOlder` unchanged so superseded
 * live streaming/tool entries are never retained as stale duplicates.
 */
export function retainShiftedOlderEntries(
  loadedOlder: readonly ChildTranscriptEntryDto[],
  previousEntries: readonly ChildTranscriptEntryDto[],
  nextLive: readonly ChildTranscriptEntryDto[]
): ChildTranscriptEntryDto[] {
  if (loadedOlder.length === 0 || nextLive.length === 0) return [...loadedOlder];
  const liveStartSeq = nextLive[0].seq;
  const promoted = previousEntries.filter(
    (entry) => entry.seq < liveStartSeq && isImmutableTranscriptEntry(entry)
  );
  return promoted.length > 0 ? mergeTranscriptEntries(loadedOlder, promoted) : [...loadedOlder];
}

/**
 * Combines explicitly loaded older pages with a refreshed live tail.
 * When no older history has been loaded via "Load earlier", returns `nextLive` directly so
 * streaming deltas or tool rows whose `seq` advances are never kept as stale duplicates.
 */
export function applyLiveTranscriptTail(
  loadedOlder: readonly ChildTranscriptEntryDto[],
  nextLive: readonly ChildTranscriptEntryDto[]
): ChildTranscriptEntryDto[] {
  if (loadedOlder.length === 0) return [...nextLive];
  if (nextLive.length === 0) return [...loadedOlder];
  const liveStartSeq = nextLive[0].seq;
  const keptOlder = loadedOlder.filter((entry) => entry.seq < liveStartSeq);
  return keptOlder.length > 0 ? mergeTranscriptEntries(keptOlder, nextLive) : [...nextLive];
}

/**
 * sessionContextModel.ts — the arithmetic behind the Context panel.
 *
 * The panel answers four questions about one session: what it is running with,
 * how much of its context window it has used, which files it has touched, and
 * what is attached to it. Three of those come out of numbers a provider may or
 * may not have sent, and the one rule this whole file exists to enforce is that
 * a number nobody sent is never filled in. A missing model comes back
 * `missing: true` and the panel prints "not reported". A used-token count with
 * no window beside it produces no percentage, because a percentage of an
 * unknown total is a guess wearing a number's clothes.
 */

import type { EngineUsageTotalsDto } from '@/shared/api';
import { encodeRemoteWorkspacePath, parseRemoteWorkspacePath } from '@/shared/lib';

export interface SessionContextMetadata {
  model: string | null;
  effort: string | null;
  approvalPolicy: string | null;
  usedTokens: number | null;
  contextWindow: number | null;
}

export interface SessionContextConfigState {
  model?: string | null;
  reasoningEffort?: string | null;
  approvalPolicy?: string | null;
}

export interface SessionContextUsageInput {
  usedTokens?: number | null;
  contextWindow?: number | null;
  inputTokens?: number | null;
  outputTokens?: number | null;
  totalTokens?: number | null;
}

export interface SessionContextAttachment {
  id: string;
  name: string;
  mimeType: string;
  path?: string | null;
  previewUrl?: string | null;
  byteLength?: number | null;
}

export interface SessionContextEvent {
  sequence?: number;
  timestampMs?: number | null;
  payload: {
    kind: string;
    path?: string | null;
    locations?: unknown;
  };
}

export interface SessionContextFact {
  label: string;
  /** The value to show, already formatted. Empty when `missing`. */
  value: string;
  /** True when the provider did not report this. The view shows "not reported". */
  missing: boolean;
}

export interface SessionContextUsage {
  usedTokens: number | null;
  contextWindow: number | null;
  /** 0-100, or null when either number is missing. Never guessed. */
  percentUsed: number | null;
  inputTokens: number | null;
  outputTokens: number | null;
  totalTokens: number | null;
}

export interface SessionFileTouch {
  path: string;
  /** How many tool calls referenced this path. */
  count: number;
  /** Milliseconds, of the most recent reference. */
  lastTouchedMs: number;
}

/** A reported number, or null. Guards against NaN and negatives. */
function reportedNumber(value: unknown): number | null {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0) return null;
  return value;
}

/** A reported string, or null. Blank and whitespace count as not reported. */
function reportedText(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : null;
}

function fact(label: string, value: string | null): SessionContextFact {
  return value === null ? { label, value: '', missing: true } : { label, value, missing: false };
}

/** Model, effort, and access mode. A null field comes back with missing: true. */
export function sessionContextFacts(metadata: SessionContextMetadata | null): SessionContextFact[] {
  return [
    fact('Model', reportedText(metadata?.model)),
    fact('Effort', reportedText(metadata?.effort)),
    fact('Access mode', reportedText(metadata?.approvalPolicy))
  ];
}

/** Fill a null metadata field from the same session's agent config without defaulting. */
export function metadataWithConfigFallback(
  metadata: SessionContextMetadata | null,
  config: SessionContextConfigState | null | undefined
): SessionContextMetadata | null {
  if (!metadata && !config) return null;
  return {
    model: reportedText(metadata?.model) ?? reportedText(config?.model),
    effort: reportedText(metadata?.effort) ?? reportedText(config?.reasoningEffort),
    approvalPolicy: reportedText(metadata?.approvalPolicy) ?? reportedText(config?.approvalPolicy),
    usedTokens: reportedNumber(metadata?.usedTokens),
    contextWindow: reportedNumber(metadata?.contextWindow)
  };
}

/** Projects `.NET` `engine/usage` totals without inventing context-window figures. */
export function usageInputFromEngineTotals(
  totals: EngineUsageTotalsDto | null
): SessionContextUsageInput | null {
  if (!totals) return null;
  const inputTokens = reportedNumber(totals.inputTokens);
  const outputTokens = reportedNumber(totals.outputTokens);
  const totalTokens =
    inputTokens !== null && outputTokens !== null
      ? inputTokens + outputTokens
      : inputTokens ?? outputTokens;
  if (inputTokens === null && outputTokens === null) return null;
  return {
    usedTokens: null,
    contextWindow: null,
    inputTokens,
    outputTokens,
    totalTokens
  };
}

/** Never computes a percentage from a partial pair, and never invents a context window. */
export function sessionContextUsage(
  metadata: SessionContextMetadata | null,
  usage: SessionContextUsageInput | null | undefined
): SessionContextUsage {
  const reportedUsedTokens =
    reportedNumber(usage?.usedTokens) ?? reportedNumber(metadata?.usedTokens);
  const contextWindow =
    reportedNumber(usage?.contextWindow) ?? reportedNumber(metadata?.contextWindow);
  const inputTokens = reportedNumber(usage?.inputTokens);
  const outputTokens = reportedNumber(usage?.outputTokens);
  const explicitTotalTokens = reportedNumber(usage?.totalTokens);
  const requestTokens =
    inputTokens !== null && outputTokens !== null ? inputTokens + outputTokens : null;
  const legacyCumulativeUsage =
    explicitTotalTokens === null &&
    reportedUsedTokens !== null &&
    contextWindow !== null &&
    reportedUsedTokens > contextWindow &&
    requestTokens !== null &&
    requestTokens <= contextWindow;
  const usedTokens = legacyCumulativeUsage ? requestTokens : reportedUsedTokens;
  const percentUsed =
    usedTokens !== null && contextWindow !== null && contextWindow > 0
      ? Math.min(100, Math.round((usedTokens / contextWindow) * 100))
      : null;

  return {
    usedTokens,
    contextWindow,
    percentUsed,
    inputTokens,
    outputTokens,
    totalTokens: legacyCumulativeUsage ? reportedUsedTokens : explicitTotalTokens
  };
}

function workspaceChangePath(root: string, path: string): string {
  const trimmed = path.trim();
  if (!trimmed || parseRemoteWorkspacePath(trimmed)) return trimmed;
  const remote = parseRemoteWorkspacePath(root);
  if (remote) {
    const nativePath = trimmed.startsWith('/')
      ? trimmed
      : `${remote.path.replace(/\/+$/, '')}/${trimmed.replace(/^\/+/, '')}`;
    return encodeRemoteWorkspacePath(remote.machine, nativePath);
  }
  if (trimmed.startsWith('/')) return trimmed;
  return root ? `${root.replace(/\/+$/, '')}/${trimmed.replace(/^\/+/, '')}` : trimmed;
}

/** Every path a single tool-call payload names, in the order it names them. */
function pathsInPayload(payload: SessionContextEvent['payload']): string[] {
  if (
    payload.kind !== 'tool' &&
    payload.kind !== 'toolCall' &&
    payload.kind !== 'toolCallUpdate' &&
    payload.kind !== 'turnDiff'
  ) {
    return [];
  }
  const paths: string[] = [];
  const direct = reportedText(payload.path);
  if (direct !== null) {
    paths.push(
      ...direct
        .split(/\r?\n/)
        .map((path) => path.trim())
        .filter(Boolean)
    );
  }

  const locations = payload.locations;
  const entries = Array.isArray(locations) ? locations : locations ? [locations] : [];
  for (const entry of entries) {
    const asText = reportedText(entry);
    if (asText !== null) {
      paths.push(asText);
      continue;
    }
    if (entry && typeof entry === 'object' && !Array.isArray(entry)) {
      const nested = reportedText((entry as Record<string, unknown>).path);
      if (nested !== null) paths.push(nested);
    }
  }

  return paths;
}

const MAX_FILES_TOUCHED = 50;

export function sessionFilesTouched(
  events: readonly SessionContextEvent[],
  root = ''
): SessionFileTouch[] {
  const touches = new Map<string, SessionFileTouch>();
  const workspaceRoot = root.replace(/\/+$/, '');

  for (const event of events) {
    const timestampMs = reportedNumber(event.timestampMs) ?? 0;
    const resolvedPaths = pathsInPayload(event.payload)
      .map((path) => workspaceChangePath(root, path))
      .filter((path) => path.length > 0 && path.replace(/\/+$/, '') !== workspaceRoot);
    for (const path of new Set(resolvedPaths)) {
      const existing = touches.get(path);
      if (existing) {
        existing.count += 1;
        existing.lastTouchedMs = Math.max(existing.lastTouchedMs, timestampMs);
      } else {
        touches.set(path, { path, count: 1, lastTouchedMs: timestampMs });
      }
    }
  }

  return [...touches.values()]
    .sort((left, right) => right.lastTouchedMs - left.lastTouchedMs || left.path.localeCompare(right.path))
    .slice(0, MAX_FILES_TOUCHED);
}

export function sessionAttachments(
  current: readonly SessionContextAttachment[],
  unclaimed: readonly SessionContextAttachment[] = [],
  sent: Readonly<Record<string, readonly SessionContextAttachment[]>> = {}
): SessionContextAttachment[] {
  const byId = new Map<string, SessionContextAttachment>();
  for (const attachment of [current, unclaimed, ...Object.values(sent)].flat()) {
    if (!byId.has(attachment.id)) byId.set(attachment.id, attachment);
  }
  return [...byId.values()];
}

/** A token count with thousands separators, for a line a person reads. */
export function formatTokenCount(value: number): string {
  return value.toLocaleString('en-US');
}

/** The last segment of a path, for the row's headline. */
export function fileNameOf(path: string): string {
  const segments = path.split('/').filter((segment) => segment.length > 0);
  return segments.at(-1) ?? path;
}

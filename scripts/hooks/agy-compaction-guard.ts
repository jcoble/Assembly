#!/usr/bin/env node
// Antigravity PreInvocation compaction & pending-task reminder hook (.agents/hooks.json).
// O(1) fast path: checks statSync(transcriptPath).size === state.offset first; reads ONLY delta bytes
// when the transcript grew, injecting an Invariant Reminder Card ONLY when compaction just happened
// or a Notion task stamp/body follow-up is pending. Never injects on normal turns.
import { createHash } from 'node:crypto';
import { closeSync, existsSync, openSync, readSync, statSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { readGuardState, writeGuardState } from './agy-guard-state.ts';
import { LIVE_RUNBOOK_URL, LIVE_RUNBOOK_UUID } from './agy-session-start.ts';

export interface PreInvocationPayload {
  conversationId?: string;
  transcriptPath?: string;
  workspacePaths?: string[];
  cwd?: string;
  invocationNum?: number;
  initialNumSteps?: number;
}

export interface PreInvocationOutput {
  injectSteps?: Array<{
    systemMessage: {
      systemMessage: string;
    };
  }>;
}

export interface CompactionGuardOptions {
  stateDir?: string;
}

const CHECKPOINT_FALLBACK_RE = /(?<!\\)"type"\s*:\s*"(?:CORTEX_STEP_TYPE_)?CHECKPOINT"/g;

function isCheckpointType(value: unknown): boolean {
  return value === 'CHECKPOINT' || value === 'CORTEX_STEP_TYPE_CHECKPOINT';
}

export function countCheckpointsInDelta(deltaText: string): number {
  if (!deltaText.includes('CHECKPOINT')) return 0;
  let count = 0;
  for (const rawLine of deltaText.split('\n')) {
    const line = rawLine.trim();
    if (!line || !line.includes('CHECKPOINT')) continue;
    try {
      const parsed = JSON.parse(line) as { type?: unknown; step?: { type?: unknown } } | null;
      if (parsed && typeof parsed === 'object') {
        if (isCheckpointType(parsed.type) || isCheckpointType(parsed.step?.type)) count++;
        continue;
      }
    } catch {
      // Partial or non-standard JSONL delta: fall back to unescaped JSON key/value match.
    }
    const matches = line.match(CHECKPOINT_FALLBACK_RE);
    if (matches) count += matches.length;
  }
  return count;
}

function isCompleteJsonText(text: string): boolean {
  const trimmed = text.trim();
  if (!trimmed) return true;
  try {
    JSON.parse(trimmed);
    return true;
  } catch {
    return false;
  }
}

function readDeltaChunk(
  filePath: string,
  startOffset: number,
  byteLength: number
): { text: string; consumedBytes: number } {
  if (byteLength <= 0) return { text: '', consumedBytes: 0 };
  const fd = openSync(filePath, 'r');
  try {
    const buf = Buffer.allocUnsafe(byteLength);
    let total = 0;
    while (total < byteLength) {
      const n = readSync(fd, buf, total, byteLength - total, startOffset + total);
      if (n <= 0) break;
      total += n;
    }
    const readBuf = buf.subarray(0, total);
    if (total === 0) return { text: '', consumedBytes: 0 };
    const lastNl = readBuf.lastIndexOf(0x0a);
    if (lastNl === total - 1) {
      return { text: readBuf.toString('utf8'), consumedBytes: total };
    }
    // Mid-line flush without trailing newline: consume full chunk only if trailing bytes parse as valid JSON;
    // otherwise advance only through the last newline so a split CHECKPOINT line is never skipped.
    const tail = readBuf.subarray(lastNl + 1).toString('utf8');
    if (isCompleteJsonText(tail)) {
      return { text: readBuf.toString('utf8'), consumedBytes: total };
    }
    if (lastNl < 0) return { text: '', consumedBytes: 0 };
    const completeBytes = lastNl + 1;
    return { text: readBuf.subarray(0, completeBytes).toString('utf8'), consumedBytes: completeBytes };
  } finally {
    closeSync(fd);
  }
}

function resolveStateKey(payload: PreInvocationPayload): string | null {
  if (payload.conversationId && payload.conversationId.trim()) return payload.conversationId.trim();
  if (payload.transcriptPath && payload.transcriptPath.trim()) {
    return 'tx-' + createHash('sha256').update(payload.transcriptPath).digest('hex').slice(0, 16);
  }
  return null;
}

function buildReminderCard(options: {
  compacted: boolean;
  checkpointCount: number;
  pendingTaskStamp: boolean;
  pendingTaskBody: boolean;
}): string {
  const lines: string[] = [];
  if (options.compacted) {
    lines.push(`[Assembly Post-Compaction Reminder | checkpoint #${options.checkpointCount}]`);
    lines.push(
      `Re-anchor on your active Notion task and Live Runbook (${LIVE_RUNBOOK_URL} / ${LIVE_RUNBOOK_UUID}).`
    );
    lines.push(
      'Invariants: Notion = sole source of truth (no brain/ specs), `[TSK-XXXX] - <Title>`, zero live data/workbox SSH (`workbox-test` only), zero verification workarounds, <= 600 lines, 3-Kind tests only.'
    );
    if (options.checkpointCount >= 4) {
      lines.push(
        `Context has compacted ${options.checkpointCount} times — recommend completing the current milestone and handing off cleanly to a fresh session.`
      );
    }
  }
  if (options.pendingTaskStamp || options.pendingTaskBody) {
    const todo: string[] = [];
    if (options.pendingTaskStamp) todo.push('stamp the Notion task title as `[TSK-XXXX] - <Title>`');
    if (options.pendingTaskBody) todo.push('populate the empty Notion task body (`API-update-page-markdown` / `API-patch-block-children`)');
    lines.push(`[Notion Task Follow-Up Required] Immediately ${todo.join(' and ')} before moving on.`);
  }
  return lines.join('\n');
}

export function evaluateCompactionGuard(
  payload: PreInvocationPayload,
  options: CompactionGuardOptions = {}
): PreInvocationOutput {
  const stateKey = resolveStateKey(payload);
  if (!stateKey) return {};

  const state = readGuardState(stateKey, options.stateDir);
  let nextOffset = state.offset;
  let nextCheckpointCount = state.checkpointCount;
  let compacted = false;
  let stateChanged = false;

  const transcriptPath = payload.transcriptPath?.trim();
  if (transcriptPath && existsSync(transcriptPath)) {
    try {
      const size = statSync(transcriptPath).size;
      if (size !== state.offset) {
        const startOffset = size < state.offset ? 0 : state.offset;
        const baseCheckpoints = size < state.offset ? 0 : state.checkpointCount;
        const { text, consumedBytes } = readDeltaChunk(transcriptPath, startOffset, size - startOffset);
        const deltaCheckpoints = countCheckpointsInDelta(text);
        nextOffset = startOffset + consumedBytes;
        nextCheckpointCount = baseCheckpoints + deltaCheckpoints;
        compacted = nextCheckpointCount > baseCheckpoints;
        stateChanged = nextOffset !== state.offset || nextCheckpointCount !== state.checkpointCount;
      }
    } catch {
      // Unreadable transcript must never block model invocation.
    }
  }

  if (stateChanged) {
    writeGuardState(
      stateKey,
      { ...state, offset: nextOffset, checkpointCount: nextCheckpointCount },
      options.stateDir
    );
  }

  const pendingTaskStamp = state.pendingTaskStamp === true;
  const pendingTaskBody = state.pendingTaskBody === true;
  if (!compacted && !pendingTaskStamp && !pendingTaskBody) {
    return {};
  }

  const message = buildReminderCard({
    compacted,
    checkpointCount: nextCheckpointCount,
    pendingTaskStamp,
    pendingTaskBody
  });
  return {
    injectSteps: [{ systemMessage: { systemMessage: message } }]
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  try {
    const payload = raw.trim() ? (JSON.parse(raw) as PreInvocationPayload) : {};
    process.stdout.write(JSON.stringify(evaluateCompactionGuard(payload)) + '\n');
  } catch {
    process.stdout.write('{}\n');
  }
}

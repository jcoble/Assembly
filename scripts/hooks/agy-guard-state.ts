// Atomic per-conversation guard state stored in os.tmpdir() for Antigravity hooks
// (shared by agy-pre-tool.ts, agy-compaction-guard.ts, and agy-stop-guard.ts).
import { existsSync, mkdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';

export interface AgyGuardState {
  offset: number;
  checkpointCount: number;
  pendingTaskStamp?: boolean;
  pendingTaskBody?: boolean;
  createdTaskAt?: string;
}

export function safeConversationId(conversationId?: string): string {
  const raw = (conversationId ?? '').trim();
  if (!raw) return 'default';
  const cleaned = raw.replace(/[^A-Za-z0-9_-]/g, '_').slice(0, 128);
  return cleaned || 'default';
}

export function guardStatePath(conversationId?: string, stateDir?: string): string {
  const dir = stateDir || process.env.AGY_GUARD_STATE_DIR || tmpdir();
  return join(dir, `agy-guard-${safeConversationId(conversationId)}.json`);
}

export function defaultGuardState(): AgyGuardState {
  return { offset: 0, checkpointCount: 0 };
}

export function readGuardState(conversationId?: string, stateDir?: string): AgyGuardState {
  const path = guardStatePath(conversationId, stateDir);
  if (!existsSync(path)) return defaultGuardState();
  try {
    const parsed = JSON.parse(readFileSync(path, 'utf8')) as Partial<AgyGuardState> | null;
    if (!parsed || typeof parsed !== 'object') return defaultGuardState();
    const state: AgyGuardState = {
      offset:
        typeof parsed.offset === 'number' && Number.isFinite(parsed.offset) && parsed.offset >= 0
          ? parsed.offset
          : 0,
      checkpointCount:
        typeof parsed.checkpointCount === 'number' &&
        Number.isFinite(parsed.checkpointCount) &&
        parsed.checkpointCount >= 0
          ? Math.floor(parsed.checkpointCount)
          : 0
    };
    if (typeof parsed.pendingTaskStamp === 'boolean') state.pendingTaskStamp = parsed.pendingTaskStamp;
    if (typeof parsed.pendingTaskBody === 'boolean') state.pendingTaskBody = parsed.pendingTaskBody;
    if (typeof parsed.createdTaskAt === 'string' && parsed.createdTaskAt) state.createdTaskAt = parsed.createdTaskAt;
    return state;
  } catch {
    return defaultGuardState();
  }
}

export function writeGuardState(
  conversationId: string | undefined,
  state: AgyGuardState,
  stateDir?: string
): void {
  const target = guardStatePath(conversationId, stateDir);
  mkdirSync(dirname(target), { recursive: true });
  const tmp = `${target}.${process.pid}.${Date.now()}.${Math.random().toString(16).slice(2)}.tmp`;
  try {
    writeFileSync(tmp, JSON.stringify(state) + '\n', { encoding: 'utf8', mode: 0o600 });
    renameSync(tmp, target);
  } catch (error) {
    try {
      rmSync(tmp, { force: true });
    } catch {
      // Ignore cleanup failures after write error.
    }
    throw error;
  }
}

export function updateGuardState(
  conversationId: string | undefined,
  updater: (prev: AgyGuardState) => AgyGuardState,
  stateDir?: string
): AgyGuardState {
  const prev = readGuardState(conversationId, stateDir);
  const next = updater(prev);
  writeGuardState(conversationId, next, stateDir);
  return next;
}

/**
 * Live output tail watch for running Project Actions over `.NET` `/socket/terminal`.
 *
 * Subscribe FIRST per terminal, then catch up via paged `terminal/read` bounded to the
 * last 64 KiB, deduplicating overlapping live `OutputRow` chunks by exact byte offset.
 * Zero polling, zero timers, clean disposal via `AbortScope`.
 */

import { isSocketAbort, type TerminalOutputDto, type TopicEvent } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  decodeTerminalBytes,
  listProjectActionTerminals,
  readProjectActionTerminalOutput,
  subscribeProjectActionOutput
} from '../api/projectActionsSocket';
import { appendOutputTail, RUN_OUTPUT_TAIL_CHARS } from './runOutputTail';

export interface RunOutputWatch {
  stop(): void;
}

const MAX_TAIL_PAGES = 8;

interface WatchedTerminalState {
  id: string;
  decoder: TextDecoder;
  tail: string[];
  nextOffset: number;
  hydrating: boolean;
  queued: TerminalOutputDto[];
  exited: boolean;
  unsub: (() => void) | null;
}

export async function watchProjectActionOutput(
  terminalIds: readonly string[],
  onTail: (terminalId: string, tail: string[]) => void,
  onExit?: (terminalId: string, exitCode: number | null) => void
): Promise<RunOutputWatch> {
  const scope = createAbortScope();
  const states = new Map<string, WatchedTerminalState>();
  let stopped = false;

  const watch: RunOutputWatch = {
    stop(): void {
      if (stopped) return;
      stopped = true;
      scope.dispose();
      for (const state of states.values()) {
        state.unsub?.();
        state.unsub = null;
        state.queued = [];
      }
      states.clear();
    }
  };

  const uniqueIds = [...new Set(terminalIds.filter((id) => id.trim() !== ''))];
  if (uniqueIds.length === 0) return watch;

  const signal = scope.signal;
  let existingById = new Map<string, { exitCode?: number | null }>();
  try {
    const listed = await listProjectActionTerminals({ signal });
    if (stopped || signal.aborted) return watch;
    for (const info of listed) {
      existingById.set(info.id, info);
    }
  } catch (err) {
    if (stopped || signal.aborted || isSocketAbort(err)) return watch;
    return watch;
  }

  function applyRow(state: WatchedTerminalState, row: TerminalOutputDto): void {
    if (stopped) return;
    if (row.data) {
      const bytes = decodeTerminalBytes(row.data);
      if (bytes.length > 0) {
        const rowStart =
          row.prevSeq ??
          (row.seq !== null && row.seq !== undefined ? row.seq - bytes.length : state.nextOffset);
        const rowEnd = row.seq ?? rowStart + bytes.length;
        if (rowEnd > state.nextOffset) {
          const slice =
            rowStart < state.nextOffset ? bytes.subarray(state.nextOffset - rowStart) : bytes;
          if (slice.length > 0) {
            const text = state.decoder.decode(slice, { stream: true });
            if (text) {
              state.tail = appendOutputTail(state.tail, text);
              onTail(state.id, state.tail);
            }
          }
          state.nextOffset = rowEnd;
        }
      }
    }
    if (row.exit !== null && row.exit !== undefined && !state.exited) {
      state.exited = true;
      const flush = state.decoder.decode();
      if (flush) {
        state.tail = appendOutputTail(state.tail, flush);
        onTail(state.id, state.tail);
      }
      onExit?.(state.id, row.exit);
    }
  }

  for (const id of uniqueIds) {
    const info = existingById.get(id);
    if (!info) continue;

    const state: WatchedTerminalState = {
      id,
      decoder: new TextDecoder('utf-8'),
      tail: [],
      nextOffset: 0,
      hydrating: true,
      queued: [],
      exited: false,
      unsub: null
    };
    states.set(id, state);

    // Subscribe FIRST before paged catch-up so no output between read and live stream is lost.
    state.unsub = subscribeProjectActionOutput(id, (event: TopicEvent<TerminalOutputDto>) => {
      if (stopped) return;
      if (event.type !== 'change') return;
      if (state.hydrating) {
        state.queued.push(event.item);
      } else {
        applyRow(state, event.item);
      }
    });

    try {
      let piece = await readProjectActionTerminalOutput(id, 0, { signal });
      if (stopped || signal.aborted) return watch;

      if (piece.end - piece.offset > RUN_OUTPUT_TAIL_CHARS) {
        const tailStart = Math.max(piece.offset, piece.end - RUN_OUTPUT_TAIL_CHARS);
        piece = await readProjectActionTerminalOutput(id, tailStart, { signal });
        if (stopped || signal.aborted) return watch;
      }

      const targetEnd = piece.end;
      let cursor = piece.offset;
      let pages = 0;

      while (pages < MAX_TAIL_PAGES) {
        pages += 1;
        const bytes = decodeTerminalBytes(piece.data);
        if (piece.offset > cursor) cursor = piece.offset;
        if (bytes.length > 0) {
          const take = Math.min(bytes.length, Math.max(0, targetEnd - cursor));
          if (take > 0) {
            const slice = take === bytes.length ? bytes : bytes.subarray(0, take);
            const text = state.decoder.decode(slice, { stream: true });
            if (text) state.tail = appendOutputTail(state.tail, text);
            cursor += take;
          }
        }
        if (cursor >= targetEnd || bytes.length === 0) break;
        piece = await readProjectActionTerminalOutput(id, cursor, { signal });
        if (stopped || signal.aborted) return watch;
      }

      state.nextOffset = Math.max(state.nextOffset, cursor);
      onTail(id, state.tail);

      state.hydrating = false;
      const buffered = state.queued;
      state.queued = [];
      for (const row of buffered) applyRow(state, row);

      if (info.exitCode !== null && info.exitCode !== undefined && !state.exited) {
        state.exited = true;
        onExit?.(id, info.exitCode);
      }
    } catch (err) {
      state.hydrating = false;
      state.queued = [];
      if (stopped || signal.aborted || isSocketAbort(err)) return watch;
    }
  }

  return watch;
}

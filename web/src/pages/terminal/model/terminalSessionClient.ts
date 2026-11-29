/**
 * Pure .NET `/socket/terminal` session controller (ported from mac-command-bar's `terminalService.ts`).
 *
 * Enforces the .NET terminal wire invariants:
 * - Session-owned terminals pass `owner: sessionId` (routed via `RoutedTerminals` with qualified IDs).
 * - Subscribe to `terminal` topic FIRST, then catch up via paged `terminal/read` (<= 1 MiB per page).
 * - Deduplicate overlapping live `OutputRow` chunks by exact byte offset (`prevSeq`/`seq`), ignoring
 *   empty remote boundary markers.
 * - Serialize interactive keystrokes one `terminal/write` in flight at a time.
 * - Distinguish `uncertain` and `unavailable` (`connection_lost`, `terminal_missing`, `source_changed`)
 *   from an observed numeric `exitCode`.
 * - `dispose()` aborts in-flight calls and unsubscribes cleanly without killing the backend PTY.
 */

import type {
  TerminalInfoDto,
  TerminalOutputDto,
  TerminalReadDto,
  TopicEvent
} from '@/shared/api';

export type TerminalConnectionState =
  | 'starting'
  | 'ready'
  | 'ended'
  | 'unavailable'
  | 'uncertain'
  | 'error';

export type TerminalUnavailableReason =
  | 'connection_lost'
  | 'terminal_missing'
  | 'source_changed';

export interface TerminalSessionSnapshot {
  state: TerminalConnectionState;
  terminalId: string | null;
  exitCode: number | null;
  unavailableReason: TerminalUnavailableReason | null;
  error: string | null;
}

export interface TerminalStartRequest {
  owner?: string;
  cwd?: string;
  shell?: string;
  command?: string;
  cols?: number;
  rows?: number;
}

export interface TerminalSessionTransport {
  start(args: TerminalStartRequest, options?: { signal?: AbortSignal }): Promise<TerminalInfoDto>;
  list?(owner?: string, options?: { signal?: AbortSignal }): Promise<TerminalInfoDto[]>;
  read(terminal: string, offset: number, options?: { signal?: AbortSignal }): Promise<TerminalReadDto>;
  write(terminal: string, base64Data: string): Promise<void>;
  resize(terminal: string, cols: number, rows: number): Promise<void>;
  close(terminal: string): Promise<void>;
  subscribe(terminal: string, listener: (event: TopicEvent<TerminalOutputDto>) => void): () => void;
  encodeInput(text: string): string;
  decodeBytes(base64: string | null | undefined): Uint8Array;
  errorCode(error: unknown): string | null;
  isAbortError(error: unknown): boolean;
  isConnectionLostError(error: unknown): boolean;
}

export interface TerminalSessionClient {
  readonly snapshot: TerminalSessionSnapshot;
  attach(request: TerminalStartRequest): Promise<TerminalInfoDto | null>;
  write(data: string): Promise<void>;
  resize(cols: number, rows: number): Promise<void>;
  reconnect(): Promise<void>;
  restart(request: TerminalStartRequest): Promise<TerminalInfoDto | null>;
  markUncertain(message: string): void;
  dispose(): void;
}

const REPLAY_MAX_BYTES = 4 * 1024 * 1024;
const MAX_REPLAY_PAGES = 32;
const MIN_COLS = 20;
const MAX_COLS = 300;
const MIN_ROWS = 4;
const MAX_ROWS = 100;

function clampCols(cols: number): number {
  return Math.max(MIN_COLS, Math.min(MAX_COLS, Math.trunc(cols)));
}

function clampRows(rows: number): number {
  return Math.max(MIN_ROWS, Math.min(MAX_ROWS, Math.trunc(rows)));
}

function isUnavailableCode(code: string | null): code is TerminalUnavailableReason {
  return code === 'connection_lost' || code === 'terminal_missing' || code === 'source_changed';
}

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

/**
 * Sends a terminal's keystrokes with one write in flight at a time. Keys typed meanwhile
 * go out next as one write, so they arrive in order even when the backend runs each
 * request concurrently.
 */
export function createTerminalInput(
  write: (terminalId: string, data: string) => Promise<unknown>
): (terminalId: string, data: string) => Promise<void> {
  let pending = '';
  let pendingId = '';
  let sending = false;
  return async (terminalId, data) => {
    if (pendingId !== terminalId) {
      pending = data;
      pendingId = terminalId;
    } else {
      pending += data;
    }
    if (sending) return;
    sending = true;
    try {
      while (pending) {
        const chunk = pending;
        const target = pendingId;
        pending = '';
        await write(target, chunk);
      }
    } finally {
      sending = false;
    }
  };
}

export function createTerminalSessionClient(options: {
  transport: TerminalSessionTransport;
  onBytes: (bytes: Uint8Array) => void;
  onSnapshot?: (snapshot: TerminalSessionSnapshot) => void;
}): TerminalSessionClient {
  const { transport, onBytes, onSnapshot } = options;

  let snapshot: TerminalSessionSnapshot = {
    state: 'starting',
    terminalId: null,
    exitCode: null,
    unavailableReason: null,
    error: null
  };

  let disposed = false;
  let controller = new AbortController();
  let unsub: (() => void) | null = null;
  let hydrating = false;
  let hasSeenState = false;
  let nextOffset = 0;
  let lastSize = '';
  let queued: TerminalOutputDto[] = [];
  let observedExitCode: number | null = null;
  let activeGeneration = 0;
  let activeOwner: string | undefined = undefined;

  async function closeBestEffort(terminalId: string): Promise<void> {
    try {
      await transport.close(terminalId);
    } catch {
      // Best-effort cleanup of an orphaned or ended terminal.
    }
  }

  const sendInput = createTerminalInput(async (terminalId, data) => {
    await transport.write(terminalId, transport.encodeInput(data));
  });

  function update(patch: Partial<TerminalSessionSnapshot>): void {
    if (disposed) return;
    snapshot = { ...snapshot, ...patch };
    onSnapshot?.(snapshot);
  }

  function resetAttachment(): void {
    activeGeneration += 1;
    controller.abort();
    controller = new AbortController();
    unsub?.();
    unsub = null;
    hydrating = false;
    hasSeenState = false;
    nextOffset = 0;
    lastSize = '';
    queued = [];
    observedExitCode = null;
  }

  function applyError(cause: unknown, generation: number): void {
    if (disposed || generation !== activeGeneration || transport.isAbortError(cause)) return;
    const code = transport.errorCode(cause);
    const message = errorMessage(cause);
    if (transport.isConnectionLostError(cause) || code === 'uncertain') {
      update({
        state: 'uncertain',
        exitCode: null,
        unavailableReason: null,
        error: message
      });
      return;
    }
    if (isUnavailableCode(code)) {
      if (code !== 'connection_lost') {
        unsub?.();
        unsub = null;
      }
      update({
        state: 'unavailable',
        exitCode: null,
        unavailableReason: code,
        error: message
      });
      return;
    }
    update({
      state: 'error',
      exitCode: null,
      unavailableReason: null,
      error: message
    });
  }

  function deliverRow(row: TerminalOutputDto, generation: number): void {
    if (disposed || generation !== activeGeneration) return;
    if (row.unavailable) {
      update({
        state: 'unavailable',
        exitCode: null,
        unavailableReason: row.unavailable,
        error: null
      });
      return;
    }
    if (row.data) {
      const bytes = transport.decodeBytes(row.data);
      // Ignore empty boundary markers emitted by RemoteTerminalSocket before catch-up chunks.
      if (bytes.length > 0) {
        const rowStart =
          row.prevSeq ?? (row.seq !== null && row.seq !== undefined ? row.seq - bytes.length : nextOffset);
        const rowEnd = row.seq ?? rowStart + bytes.length;
        if (rowEnd > nextOffset) {
          const slice = rowStart < nextOffset ? bytes.subarray(nextOffset - rowStart) : bytes;
          if (slice.length > 0) {
            onBytes(slice);
          }
          nextOffset = rowEnd;
        }
        if (
          snapshot.state === 'uncertain' ||
          (snapshot.state === 'unavailable' && snapshot.unavailableReason === 'connection_lost')
        ) {
          update({ state: 'ready', unavailableReason: null, error: null });
        }
      }
    }
    if (row.exit !== null && row.exit !== undefined) {
      observedExitCode = row.exit;
      update({
        state: 'ended',
        exitCode: row.exit,
        unavailableReason: null,
        error: null
      });
    }
  }

  async function catchUp(
    terminalId: string,
    fromOffset: number,
    isInitial: boolean,
    generation: number,
    signal: AbortSignal
  ): Promise<boolean> {
    hydrating = true;
    try {
      let piece = await transport.read(terminalId, fromOffset, { signal });
      if (disposed || signal.aborted || generation !== activeGeneration) return false;

      if (isInitial && fromOffset === 0 && piece.end - piece.offset > REPLAY_MAX_BYTES) {
        const tailStart = Math.max(piece.offset, piece.end - REPLAY_MAX_BYTES);
        piece = await transport.read(terminalId, tailStart, { signal });
        if (disposed || signal.aborted || generation !== activeGeneration) return false;
      }

      const targetEnd = piece.end;
      let cursor = piece.offset;
      let pages = 0;

      while (pages < MAX_REPLAY_PAGES) {
        pages += 1;
        const bytes = transport.decodeBytes(piece.data);
        if (piece.offset > cursor) cursor = piece.offset;
        if (bytes.length > 0) {
          const remaining = Math.max(0, targetEnd - cursor);
          const take = Math.min(bytes.length, remaining);
          if (take > 0) {
            const slice = take === bytes.length ? bytes : bytes.subarray(0, take);
            if (cursor + take > nextOffset) {
              const skip = Math.max(0, nextOffset - cursor);
              if (skip < slice.length) {
                onBytes(skip === 0 ? slice : slice.subarray(skip));
              }
              nextOffset = cursor + take;
            }
            cursor += take;
          }
        }
        if (cursor >= targetEnd || bytes.length === 0) break;
        piece = await transport.read(terminalId, cursor, { signal });
        if (disposed || signal.aborted || generation !== activeGeneration) return false;
      }

      nextOffset = Math.max(nextOffset, cursor);
      hydrating = false;

      const buffered = queued;
      queued = [];
      for (const row of buffered) {
        deliverRow(row, generation);
      }
      return true;
    } catch (cause) {
      hydrating = false;
      queued = [];
      applyError(cause, generation);
      return false;
    }
  }

  function handleTopicEvent(event: TopicEvent<TerminalOutputDto>, generation: number): void {
    if (disposed || generation !== activeGeneration) return;
    if (event.type === 'state') {
      if (!hasSeenState) {
        hasSeenState = true;
        return;
      }
      // Subsequent state frame means `/socket/terminal` reconnected and re-subscribed.
      void reconnect();
      return;
    }
    if (event.type === 'error') {
      const code = event.code;
      if (isUnavailableCode(code)) {
        update({
          state: 'unavailable',
          exitCode: null,
          unavailableReason: code,
          error: event.message
        });
      } else if (code === 'uncertain') {
        update({
          state: 'uncertain',
          exitCode: null,
          unavailableReason: null,
          error: event.message
        });
      } else {
        update({
          state: 'error',
          exitCode: null,
          unavailableReason: null,
          error: event.message
        });
      }
      return;
    }
    if (hydrating) {
      queued.push(event.item);
      return;
    }
    deliverRow(event.item, generation);
  }

  async function attach(request: TerminalStartRequest): Promise<TerminalInfoDto | null> {
    if (disposed) return null;
    resetAttachment();
    activeOwner = request.owner;
    const generation = activeGeneration;
    const signal = controller.signal;
    update({
      state: 'starting',
      terminalId: null,
      exitCode: null,
      unavailableReason: null,
      error: null
    });

    try {
      const args: TerminalStartRequest = {
        ...(request.owner ? { owner: request.owner } : request.cwd ? { cwd: request.cwd } : {}),
        ...(request.shell ? { shell: request.shell } : {}),
        ...(request.command ? { command: request.command } : {}),
        ...(request.cols !== undefined ? { cols: clampCols(request.cols) } : {}),
        ...(request.rows !== undefined ? { rows: clampRows(request.rows) } : {})
      };
      const info = await transport.start(args, { signal });
      if (disposed || signal.aborted || generation !== activeGeneration) {
        if (!request.owner && info.id) {
          void closeBestEffort(info.id);
        }
        return null;
      }

      lastSize = `${info.cols}x${info.rows}`;
      observedExitCode = info.exitCode ?? null;
      update({ terminalId: info.id });

      // Subscribe FIRST before paged `terminal/read` so `RoutedTerminals` follows remote terminals
      // and no live chunks are missed during replay.
      hydrating = true;
      unsub = transport.subscribe(info.id, (event) => handleTopicEvent(event, generation));

      const ok = await catchUp(info.id, 0, true, generation, signal);
      if (!ok || disposed || signal.aborted || generation !== activeGeneration) return info;

      if (observedExitCode !== null) {
        update({
          state: 'ended',
          exitCode: observedExitCode,
          unavailableReason: null,
          error: null
        });
      } else if (snapshot.state === 'starting') {
        update({
          state: 'ready',
          exitCode: null,
          unavailableReason: null,
          error: null
        });
      }
      return info;
    } catch (cause) {
      applyError(cause, generation);
      return null;
    }
  }

  async function reconnect(): Promise<void> {
    const id = snapshot.terminalId;
    if (disposed || !id || observedExitCode !== null || hydrating) return;
    const generation = activeGeneration;
    const signal = controller.signal;
    const ok = await catchUp(id, nextOffset, false, generation, signal);
    if (!ok || disposed || signal.aborted || generation !== activeGeneration) return;

    if (observedExitCode === null && transport.list) {
      try {
        const listed = await transport.list(activeOwner, { signal });
        if (disposed || signal.aborted || generation !== activeGeneration) return;
        const match = listed.find((item) => item.id === id);
        if (!match) {
          unsub?.();
          unsub = null;
          update({
            state: 'unavailable',
            exitCode: null,
            unavailableReason: 'terminal_missing',
            error: 'Terminal is no longer running on its host.'
          });
          return;
        }
        if (match.exitCode !== null && match.exitCode !== undefined) {
          observedExitCode = match.exitCode;
        }
      } catch (cause) {
        if (disposed || signal.aborted || generation !== activeGeneration || transport.isAbortError(cause)) {
          return;
        }
        // Keep the recovered stream state if listing fails transiently (e.g. another remote is unreachable).
      }
    }

    if (observedExitCode !== null) {
      update({ state: 'ended', exitCode: observedExitCode, unavailableReason: null, error: null });
    } else if (
      snapshot.state === 'uncertain' ||
      (snapshot.state === 'unavailable' && snapshot.unavailableReason === 'connection_lost')
    ) {
      update({ state: 'ready', unavailableReason: null, error: null });
    }
  }

  async function restart(request: TerminalStartRequest): Promise<TerminalInfoDto | null> {
    if (disposed) return null;
    const existingId = snapshot.terminalId;
    if (existingId) {
      try {
        await transport.close(existingId);
      } catch {
        // Best-effort cleanup of an ended or missing terminal before starting a replacement.
      }
    }
    if (disposed) return null;
    return await attach(request);
  }

  async function write(data: string): Promise<void> {
    const id = snapshot.terminalId;
    if (disposed || !id || snapshot.state !== 'ready') return;
    const generation = activeGeneration;
    try {
      await sendInput(id, data);
    } catch (cause) {
      applyError(cause, generation);
    }
  }

  async function resize(cols: number, rows: number): Promise<void> {
    const id = snapshot.terminalId;
    if (disposed || !id || snapshot.state !== 'ready') return;
    const nextCols = clampCols(cols);
    const nextRows = clampRows(rows);
    const key = `${nextCols}x${nextRows}`;
    if (lastSize === key) return;
    lastSize = key;
    const generation = activeGeneration;
    try {
      await transport.resize(id, nextCols, nextRows);
    } catch (cause) {
      lastSize = '';
      applyError(cause, generation);
    }
  }

  function markUncertain(message: string): void {
    if (disposed || snapshot.state === 'ended') return;
    update({
      state: 'uncertain',
      exitCode: null,
      unavailableReason: null,
      error: message
    });
  }

  function dispose(): void {
    if (disposed) return;
    disposed = true;
    resetAttachment();
  }

  return {
    get snapshot(): TerminalSessionSnapshot {
      return snapshot;
    },
    attach,
    write,
    resize,
    reconnect,
    restart,
    markUncertain,
    dispose
  };
}

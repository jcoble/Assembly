/**
 * Pure observer for Engine `sessions` stream frames during `change_checkout` operations.
 *
 * `EngineSocketStream` emits `rows: null` on `engine_events` for non-`mirror` topics
 * (`topic: "sessions"`). When an `events` frame arrives with `rows: null` (or empty),
 * this observer schedules a single non-overlapping `engine/entity` refresh (coalescing
 * bursts so transitions landing mid-fetch are never missed) until the checkout settles
 * to `ready` or `refused`.
 *
 * Zero runtime `@/` imports so Node unit tests (`node --test`) run directly.
 */

import type { EngineStreamFrame } from '@/shared/api';

export type EngineCheckoutRowOutcome = 'waiting' | 'ready' | { refused: string };

export interface EngineCheckoutObserverOptions {
  sessionId: string;
  getOperationId: () => string;
  fetchEntity: () => Promise<Record<string, unknown> | null>;
  onReady: () => void;
  onRefused: (reason: string) => void;
  onStreamError: (message: string) => void;
}

export interface EngineCheckoutObserver {
  handleFrame: (frame: EngineStreamFrame) => void;
  inspectRows: (rows: Record<string, unknown>[] | null | undefined) => void;
  requestEntityRefresh: () => void;
  dispose: () => void;
}

export function observeEngineCheckoutRow(
  item: Record<string, unknown>,
  sessionId: string,
  operationId: string
): EngineCheckoutRowOutcome {
  const id = String(item.id ?? item.entityId ?? '');
  if (id !== sessionId) return 'waiting';
  if (String(item.checkoutOperationId ?? '') !== operationId) return 'waiting';
  const state = String(item.checkoutState ?? '');
  if (state === 'ready') return 'ready';
  if (state === 'refused') {
    return { refused: String(item.checkoutReason ?? 'checkout_not_applied') };
  }
  return 'waiting';
}

export function createEngineCheckoutObserver(
  options: EngineCheckoutObserverOptions
): EngineCheckoutObserver {
  let finished = false;
  let refreshInFlight = false;
  let refreshQueued = false;

  function inspectRows(rows: Record<string, unknown>[] | null | undefined): void {
    if (!rows || finished) return;
    const operationId = options.getOperationId();
    for (const row of rows) {
      const seen = observeEngineCheckoutRow(row, options.sessionId, operationId);
      if (seen === 'ready') {
        finished = true;
        options.onReady();
        return;
      }
      if (seen !== 'waiting') {
        finished = true;
        options.onRefused(seen.refused);
        return;
      }
    }
  }

  async function runRefreshLoop(): Promise<void> {
    try {
      while (!finished) {
        refreshQueued = false;
        const entity = await options.fetchEntity();
        if (finished) return;
        if (entity) inspectRows([entity]);
        if (finished || !refreshQueued) return;
      }
    } catch {
      // Transient fetch failures during event-driven observation do not abort the switch;
      // subsequent stream events or command-receipt verification will retry.
    } finally {
      refreshInFlight = false;
      if (!finished && refreshQueued) {
        requestEntityRefresh();
      }
    }
  }

  function requestEntityRefresh(): void {
    if (finished) return;
    if (refreshInFlight) {
      refreshQueued = true;
      return;
    }
    refreshInFlight = true;
    void runRefreshLoop();
  }

  function handleFrame(frame: EngineStreamFrame): void {
    if (finished) return;
    if (frame.type === 'snapshot') {
      inspectRows(frame.items);
      return;
    }
    if (frame.type === 'events') {
      if (frame.rows && frame.rows.length > 0) {
        inspectRows(frame.rows);
        if (finished) return;
      }
      const events = frame.events ?? [];
      const cursorMatches = frame.at?.id === options.sessionId;
      const eventsMatch =
        events.some((event) => event.entityId === options.sessionId) || events.length > 0;
      if ((!frame.rows || frame.rows.length === 0) && (eventsMatch || cursorMatches)) {
        requestEntityRefresh();
      }
      return;
    }
    if (frame.type === 'reconnected') {
      requestEntityRefresh();
      return;
    }
    if (frame.type === 'error') {
      finished = true;
      options.onStreamError(frame.message || 'Could not observe checkout update.');
    }
  }

  return {
    handleFrame,
    inspectRows,
    requestEntityRefresh,
    dispose(): void {
      finished = true;
      refreshQueued = false;
    }
  };
}

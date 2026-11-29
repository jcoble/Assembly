/**
 * Coherent-cut `Assembly.Engine` stream cache (mirrors `desktop/src/core/engine/engine_store.rs`).
 * Events apply strictly in arrival order through an awaited serial drain loop (no `.then` chain).
 */

import {
  engineKeyId,
  engineScopeId,
  type EngineCursor,
  type EngineEvent,
  type EngineItem,
  type EngineKey,
  type EngineScope
} from './engineStreamKeys.ts';
import type {
  EngineStreamFrame,
  EngineSubscribeOptions,
  EngineSubscriptionHandle
} from '../socket/socketFrames.ts';

export interface EngineTransport {
  subscribeEngine: (
    options: EngineSubscribeOptions,
    listener: (frame: EngineStreamFrame) => void
  ) => EngineSubscriptionHandle;
  fetchEntitiesPage: (
    args: { refs: { kind: string; id: string }[]; after: string | null; machine: string },
    signal: AbortSignal
  ) => Promise<{ items: Record<string, unknown>[]; next: string | null }>;
  bulkGeneration: () => number;
}

type EventsFrame = Extract<EngineStreamFrame, { type: 'events' }>;

interface ScopeLeaseState {
  scope: EngineScope;
  scopeId: string;
  handle: EngineSubscriptionHandle;
  listeners: Set<() => void>;
  pendingSnapshot: Record<string, unknown>[];
  eventQueue: EventsFrame[];
  draining: boolean;
  abort: AbortController;
  coherent: boolean;
  error: string | null;
}

const ENTITY_BATCH_SIZE = 200;

function decodeRow(machine: string, value: Record<string, unknown>): EngineItem | null {
  if (typeof value.machine === 'string' && value.machine !== machine) return null;
  const kind = typeof value.entityKind === 'string' ? value.entityKind : null;
  const id = typeof value.id === 'string' ? value.id : null;
  const version = typeof value.version === 'number' && value.version >= 0 ? value.version : null;
  if (!kind || !id || version === null) return null;
  return { key: { machine, kind, id }, version, value };
}

export class EngineStreamCache {
  readonly #transport: EngineTransport;
  readonly #items = new Map<string, EngineItem>();
  readonly #scopes = new Map<string, Set<string>>();
  readonly #cursors = new Map<string, EngineCursor>();
  readonly #leases = new Map<string, ScopeLeaseState>();
  readonly #globalListeners = new Set<() => void>();

  constructor(transport: EngineTransport) {
    this.#transport = transport;
  }

  onChange(listener: () => void): () => void {
    this.#globalListeners.add(listener);
    return () => this.#globalListeners.delete(listener);
  }

  #notify(lease?: ScopeLeaseState): void {
    if (lease) {
      for (const listener of lease.listeners) listener();
    }
    for (const listener of this.#globalListeners) listener();
  }

  watch(scope: EngineScope, listener: () => void): () => void {
    const scopeId = engineScopeId(scope);
    let lease = this.#leases.get(scopeId);
    if (!lease) {
      const abort = new AbortController();
      const handle = this.#transport.subscribeEngine(
        { topic: scope.topic, key: scope.key, machine: scope.machine },
        (frame) => this.#handleFrame(scopeId, frame)
      );
      lease = {
        scope,
        scopeId,
        handle,
        listeners: new Set(),
        pendingSnapshot: [],
        eventQueue: [],
        draining: false,
        abort,
        coherent: false,
        error: null
      };
      this.#leases.set(scopeId, lease);
    }

    lease.listeners.add(listener);
    return () => {
      const current = this.#leases.get(scopeId);
      if (!current) return;
      current.listeners.delete(listener);
      if (current.listeners.size === 0) {
        current.abort.abort();
        current.eventQueue.length = 0;
        current.handle.unsubscribe();
        this.#leases.delete(scopeId);
        this.#scopes.delete(scopeId);
        this.#cursors.delete(scopeId);
        this.#pruneUnreferencedItems();
        this.#notify();
      }
    };
  }

  getItems(scope: EngineScope): EngineItem[] {
    const ids = this.#scopes.get(engineScopeId(scope));
    if (!ids) return [];
    const out: EngineItem[] = [];
    for (const id of ids) {
      const item = this.#items.get(id);
      if (item) out.push(item);
    }
    return out;
  }

  getTopicItems(topic: EngineScope['topic']): EngineItem[] {
    const out: EngineItem[] = [];
    for (const lease of this.#leases.values()) {
      if (lease.scope.topic === topic && lease.scope.key === null && lease.coherent) {
        out.push(...this.getItems(lease.scope));
      }
    }
    return out;
  }

  isScopeLoaded(scope: EngineScope): boolean {
    const lease = this.#leases.get(engineScopeId(scope));
    return Boolean(lease?.coherent && this.#cursors.has(engineScopeId(scope)));
  }

  #handleFrame(scopeId: string, frame: EngineStreamFrame): void {
    const lease = this.#leases.get(scopeId);
    if (!lease) return;

    if (frame.type === 'reconnected') {
      lease.pendingSnapshot = [];
      lease.eventQueue.length = 0;
      lease.coherent = false;
      lease.error = null;
      return;
    }

    if (frame.type === 'error') {
      lease.coherent = false;
      lease.error = frame.message;
      this.#notify(lease);
      return;
    }

    if (frame.type === 'snapshot') {
      lease.pendingSnapshot.push(...frame.items);
      if (frame.more) {
        if (lease.scope.topic === 'mirror') lease.handle.next();
        return;
      }
      const all = lease.pendingSnapshot;
      lease.pendingSnapshot = [];
      this.#commitSnapshot(lease, { through: frame.through, at: frame.at }, all);
      lease.handle.ack(frame.through);
      return;
    }

    if (frame.type === 'events') {
      lease.eventQueue.push(frame);
      if (!lease.draining) {
        void this.#drainEvents(scopeId, lease);
      }
    }
  }

  async #drainEvents(scopeId: string, lease: ScopeLeaseState): Promise<void> {
    lease.draining = true;
    try {
      while (lease.eventQueue.length > 0) {
        if (this.#leases.get(scopeId) !== lease || lease.abort.signal.aborted) return;
        const nextFrame = lease.eventQueue.shift();
        if (!nextFrame) break;
        try {
          await this.#applyEventsFrame(lease, nextFrame);
        } catch {
          if (this.#leases.get(scopeId) === lease && !lease.abort.signal.aborted) {
            lease.coherent = false;
            lease.pendingSnapshot = [];
            lease.eventQueue.length = 0;
            lease.handle.resubscribe(null, null);
          }
          return;
        }
      }
    } finally {
      lease.draining = false;
    }
  }

  async #fetchEntityBatch(refs: EngineKey[], signal: AbortSignal): Promise<Record<string, unknown>[]> {
    if (refs.length === 0) return [];
    const rows: Record<string, unknown>[] = [];
    const generation = this.#transport.bulkGeneration();

    for (let i = 0; i < refs.length; i += ENTITY_BATCH_SIZE) {
      const chunk = refs.slice(i, i + ENTITY_BATCH_SIZE);
      const machine = chunk[0].machine;
      const references = chunk.map((k) => ({ kind: k.kind, id: k.id }));
      let after: string | null = null;
      const seen = new Set<string>();

      while (true) {
        if (signal.aborted) throw new Error('aborted');
        const page = await this.#transport.fetchEntitiesPage(
          { refs: references, after, machine },
          signal
        );
        if (this.#transport.bulkGeneration() !== generation) {
          throw new Error('bulk_generation_changed');
        }
        if (Array.isArray(page.items)) {
          rows.push(...page.items);
        }
        if (!page.next) break;
        if (seen.has(page.next)) throw new Error('entity_continuation_loop');
        seen.add(page.next);
        after = page.next;
      }
    }
    return rows;
  }

  #commitSnapshot(
    lease: ScopeLeaseState,
    cursor: EngineCursor,
    rawRows: Record<string, unknown>[]
  ): void {
    const membership = new Set<string>();
    for (const raw of rawRows) {
      const decoded = decodeRow(lease.scope.machine, raw);
      if (!decoded) continue;
      const keyStr = engineKeyId(decoded.key);
      membership.add(keyStr);
      const held = this.#items.get(keyStr);
      if (!held || held.version <= decoded.version) {
        this.#items.set(keyStr, decoded);
      }
    }
    this.#scopes.set(lease.scopeId, membership);
    this.#cursors.set(lease.scopeId, cursor);
    this.#pruneUnreferencedItems();
    lease.coherent = true;
    lease.error = null;
    this.#notify(lease);
  }

  async #applyEventsFrame(lease: ScopeLeaseState, frame: EventsFrame): Promise<void> {
    const heldCursor = this.#cursors.get(lease.scopeId);
    if (!heldCursor) {
      lease.handle.resubscribe(null, null);
      return;
    }
    if (frame.through <= heldCursor.through) return;

    const changedKeys = new Map<string, EngineKey>();
    for (const ev of frame.events as EngineEvent[]) {
      if (ev.machine !== lease.scope.machine) continue;
      if (!ev.entityKind || !ev.entityId) continue;
      const key: EngineKey = { machine: lease.scope.machine, kind: ev.entityKind, id: ev.entityId };
      changedKeys.set(engineKeyId(key), key);
    }

    const rawRows =
      frame.rows !== null
        ? frame.rows
        : await this.#fetchEntityBatch([...changedKeys.values()], lease.abort.signal);

    if (this.#leases.get(lease.scopeId) !== lease || lease.abort.signal.aborted) return;

    const membership = this.#scopes.get(lease.scopeId) ?? new Set<string>();
    const present = new Set<string>();

    for (const raw of rawRows) {
      const decoded = decodeRow(lease.scope.machine, raw);
      if (!decoded) continue;
      const keyStr = engineKeyId(decoded.key);
      present.add(keyStr);
      const held = this.#items.get(keyStr);
      if (!held || held.version <= decoded.version) {
        this.#items.set(keyStr, decoded);
      }
    }

    for (const keyStr of changedKeys.keys()) {
      if (present.has(keyStr)) membership.add(keyStr);
      else membership.delete(keyStr);
    }

    this.#scopes.set(lease.scopeId, membership);
    this.#cursors.set(lease.scopeId, { through: frame.through, at: frame.at });
    this.#pruneUnreferencedItems();
    lease.coherent = true;
    lease.error = null;
    lease.handle.ack(frame.through);
    this.#notify(lease);
  }

  #pruneUnreferencedItems(): void {
    for (const keyStr of [...this.#items.keys()]) {
      let referenced = false;
      for (const membership of this.#scopes.values()) {
        if (membership.has(keyStr)) {
          referenced = true;
          break;
        }
      }
      if (!referenced) {
        this.#items.delete(keyStr);
      }
    }
  }
}

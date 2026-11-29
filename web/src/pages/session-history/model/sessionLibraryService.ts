/**
 * Session Library's imperative boundary.
 *
 * Construction is inert. Backend reads and user actions only happen when their corresponding
 * methods are called, and all effects are injected by the caller.
 */
import type { HistoryEngineSessionDto } from '../api/sessionHistorySocket.ts';
import {
  buildSessionLibrary,
  type HistoryOwnedSession,
  type HistoryProviderSession,
  type SessionLibraryRecord
} from './sessionLibraryModel.ts';

export type SessionLibraryAction = 'resume' | 'open' | 'fork' | 'archive' | 'delete';
export type SessionLibraryPlacement = 'center' | 'right';

export interface SessionLibraryActionHandlers {
  onResume?(record: SessionLibraryRecord): void | Promise<void>;
  onOpen?(record: SessionLibraryRecord): void | Promise<void>;
  onFork?(record: SessionLibraryRecord): void | Promise<void>;
  onArchive?(record: SessionLibraryRecord): void | Promise<void>;
  onDelete?(record: SessionLibraryRecord): void | Promise<void>;
}

export interface SessionLibrarySource {
  getOwnedSessions?(): readonly HistoryOwnedSession[];
  getAvailableSessions?(): readonly HistoryProviderSession[];
  readSessionEntities?(
    sessionIds: readonly string[],
    machine: string | null,
    signal?: AbortSignal
  ): Promise<HistoryEngineSessionDto[]>;
  readSessionEntity?(
    sessionId: string,
    machine: string | null,
    signal?: AbortSignal
  ): Promise<HistoryEngineSessionDto | null>;
}

export interface SessionLibraryService {
  readonly records: readonly SessionLibraryRecord[];
  refresh(
    keys?: ReadonlySet<string>,
    scope?: { projectPath: string },
    options?: { includeDetails?: boolean; signal?: AbortSignal }
  ): Promise<SessionLibraryRecord[]>;
  release(keys?: ReadonlySet<string>): void;
  resume(record: SessionLibraryRecord): Promise<void>;
  open(record: SessionLibraryRecord): Promise<void>;
  fork(record: SessionLibraryRecord): Promise<void>;
  archive(record: SessionLibraryRecord): Promise<void>;
  delete(record: SessionLibraryRecord): Promise<void>;
}

export interface SessionLibraryMountHandle {
  readonly placement: SessionLibraryPlacement;
  readonly active: boolean;
  release(): void;
}

export interface SessionLibraryMountCoordinator {
  readonly mountedPlacement: SessionLibraryPlacement | null;
  mount(placement: SessionLibraryPlacement): SessionLibraryMountHandle;
  move(placement: SessionLibraryPlacement): SessionLibraryMountHandle;
}

export function createSessionLibraryMountCoordinator(): SessionLibraryMountCoordinator {
  let current: { placement: SessionLibraryPlacement; active: boolean } | null = null;

  const handleFor = (entry: {
    placement: SessionLibraryPlacement;
    active: boolean;
  }): SessionLibraryMountHandle => ({
    placement: entry.placement,
    get active(): boolean {
      return entry.active;
    },
    release(): void {
      if (!entry.active) return;
      entry.active = false;
      if (current === entry) current = null;
    }
  });

  const mount = (placement: SessionLibraryPlacement): SessionLibraryMountHandle => {
    if (current) throw new Error(`Session Library already mounted in ${current.placement}`);
    const entry = { placement, active: true };
    current = entry;
    return handleFor(entry);
  };

  return {
    get mountedPlacement(): SessionLibraryPlacement | null {
      return current?.placement ?? null;
    },
    mount,
    move(placement): SessionLibraryMountHandle {
      if (current) handleFor(current).release();
      return mount(placement);
    }
  };
}

function enrichRecordFromEntity(
  record: SessionLibraryRecord,
  entity: HistoryEngineSessionDto | undefined | null
): SessionLibraryRecord {
  if (!entity) return record;
  return {
    ...record,
    model: entity.model ?? record.model,
    canonicalCwd: entity.folder?.trim() || record.canonicalCwd,
    title: entity.title?.trim() || record.title,
    runtimeState: entity.activityState ?? entity.state ?? record.runtimeState,
    owned: record.owned
      ? {
          ...record.owned,
          branch: entity.branch ?? record.owned.branch,
          model: entity.model ?? record.owned.model
        }
      : record.owned
  };
}

async function run(
  handler: ((record: SessionLibraryRecord) => void | Promise<void>) | undefined,
  record: SessionLibraryRecord
): Promise<void> {
  await handler?.(record);
}

export function createSessionLibraryService(
  source: SessionLibrarySource = {},
  handlers: SessionLibraryActionHandlers = {}
): SessionLibraryService {
  const held = new Map<string, SessionLibraryRecord>();
  return {
    get records(): readonly SessionLibraryRecord[] {
      return [...held.values()];
    },
    async refresh(
      keys?: ReadonlySet<string>,
      _scope?: { projectPath: string },
      options?: { includeDetails?: boolean; signal?: AbortSignal }
    ): Promise<SessionLibraryRecord[]> {
      const signal = options?.signal;
      if (signal?.aborted) return [];
      const owned = source.getOwnedSessions?.() ?? [];
      const current = source.getAvailableSessions?.() ?? [];
      const all = buildSessionLibrary(owned, current, {
        includeDetails: options?.includeDetails === true
      });
      const selected = keys ? all.filter((record) => keys.has(record.key)) : all;

      const singleTarget = options?.includeDetails && selected.length === 1 ? selected[0] : null;
      if (singleTarget?.ownedId && source.readSessionEntity) {
        const entity = await source.readSessionEntity(
          singleTarget.ownedId,
          singleTarget.machine === 'local' ? null : singleTarget.machine,
          signal
        );
        if (signal?.aborted) return [];
        const enriched = enrichRecordFromEntity(singleTarget, entity);
        held.set(enriched.key, enriched);
        return [enriched];
      }

      const byMachine = new Map<string, string[]>();
      for (const record of selected) {
        if (!record.ownedId) continue;
        const list = byMachine.get(record.machine) ?? [];
        list.push(record.ownedId);
        byMachine.set(record.machine, list);
      }

      const entityById = new Map<string, HistoryEngineSessionDto>();
      if (source.readSessionEntities && byMachine.size > 0) {
        const batches = await Promise.allSettled(
          [...byMachine.entries()].map(async ([machine, ids]) =>
            await source.readSessionEntities!(ids, machine === 'local' ? null : machine, signal)
          )
        );
        if (signal?.aborted) return [];
        for (const batch of batches) {
          if (batch.status !== 'fulfilled') continue;
          for (const item of batch.value) {
            if (item?.id) entityById.set(item.id, item);
          }
        }
      }

      const enrichedList = selected.map((record) =>
        record.ownedId ? enrichRecordFromEntity(record, entityById.get(record.ownedId)) : record
      );
      if (!keys) held.clear();
      for (const record of enrichedList) held.set(record.key, record);
      return enrichedList;
    },
    release(keys?: ReadonlySet<string>): void {
      if (!keys) held.clear();
      else for (const key of keys) held.delete(key);
    },
    resume: (record) => run(handlers.onResume, record),
    open: (record) => run(handlers.onOpen, record),
    fork: (record) => run(handlers.onFork, record),
    archive: (record) => run(handlers.onArchive, record),
    delete: (record) => run(handlers.onDelete, record)
  };
}

export const inertSessionLibraryService: SessionLibraryService = createSessionLibraryService();

export interface SessionLibraryHost {
  service: SessionLibraryService;
  rescan?(stopSignal?: AbortSignal): void | Promise<void>;
}

const registeredHost: SessionLibraryHost = { service: inertSessionLibraryService };
let hostRegistration = 0;

export function registerSessionLibraryHost(host: SessionLibraryHost): () => void {
  const registration = ++hostRegistration;
  registeredHost.service = host.service;
  registeredHost.rescan = host.rescan;
  return () => {
    if (registration !== hostRegistration) return;
    registeredHost.service = inertSessionLibraryService;
    registeredHost.rescan = undefined;
  };
}

export function sessionLibraryHost(): SessionLibraryHost {
  return registeredHost;
}

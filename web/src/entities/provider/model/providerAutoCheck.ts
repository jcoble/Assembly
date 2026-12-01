/**
 * Coordinates lazy one-shot `check_provider` auto-checks per `(machine, entityId)`.
 * Recovers cleanly when an initial catalog-before-snapshot command returns `{ applied: false }`
 * (e.g. `version_conflict`) while suppressing tight same-version retry loops.
 */

import type { EngineCommandResultDto } from '@/shared/api';
import type { ProviderRecord } from './providerRecord';

export interface AutoCheckRequest {
  entityId: string;
  machine: string;
  record?: ProviderRecord | null;
  signal?: AbortSignal;
}

export interface AutoCheckCoordinatorDeps {
  checkProvider: (args: {
    entityId: string;
    machine: string;
    expectedVersion: number;
    signal?: AbortSignal;
  }) => Promise<EngineCommandResultDto>;
  getRecord?: (machine: string, entityId: string) => ProviderRecord | null;
}

interface InFlightAutoCheck {
  expectedVersion: number;
  queued: AutoCheckRequest | null;
}

const MAX_ATTEMPTS_PER_CALL = 3;

function needsAutoCheck(record: ProviderRecord | null | undefined): boolean {
  return !(record && (record.checkedMs !== null || record.authState === 'checking'));
}

export class ProviderAutoCheckCoordinator {
  #deps: AutoCheckCoordinatorDeps;
  #completed = new Set<string>();
  #rejectedVersion = new Map<string, number>();
  #inFlight = new Map<string, InFlightAutoCheck>();

  constructor(deps: AutoCheckCoordinatorDeps) {
    this.#deps = deps;
  }

  async ensureChecked(args: AutoCheckRequest): Promise<void> {
    if (!args.machine || !args.entityId || args.signal?.aborted) return;

    const key = `${args.machine}::${args.entityId}`;
    const initialRecord =
      args.record !== undefined
        ? args.record
        : (this.#deps.getRecord?.(args.machine, args.entityId) ?? null);

    if (!needsAutoCheck(initialRecord)) {
      const active = this.#inFlight.get(key);
      if (active) active.queued = null;
      return;
    }
    if (this.#completed.has(key)) return;

    const initialVersion = initialRecord?.version ?? 0;
    const active = this.#inFlight.get(key);
    if (active) {
      if (initialVersion !== active.expectedVersion) {
        active.queued = args;
      }
      return;
    }
    if (this.#rejectedVersion.get(key) === initialVersion) return;

    let current: AutoCheckRequest | null = args;
    let currentRecord: ProviderRecord | null = initialRecord;

    for (let attempt = 0; attempt < MAX_ATTEMPTS_PER_CALL && current !== null; attempt += 1) {
      if (current.signal?.aborted) return;
      if (!needsAutoCheck(currentRecord) || this.#completed.has(key)) return;

      const expectedVersion = currentRecord?.version ?? 0;
      if (this.#rejectedVersion.get(key) === expectedVersion) return;

      const entry: InFlightAutoCheck = { expectedVersion, queued: null };
      this.#inFlight.set(key, entry);

      let applied = false;
      try {
        const result = await this.#deps.checkProvider({
          entityId: current.entityId,
          machine: current.machine,
          expectedVersion,
          signal: current.signal
        });
        applied = result.applied === true;
        if (applied) {
          this.#completed.add(key);
          this.#rejectedVersion.delete(key);
        } else {
          this.#rejectedVersion.set(key, expectedVersion);
        }
      } catch {
        this.#inFlight.delete(key);
        const followUp = entry.queued;
        if (current.signal?.aborted && followUp && !followUp.signal?.aborted) {
          const latestRecord: ProviderRecord | null =
            this.#deps.getRecord?.(followUp.machine, followUp.entityId) ?? followUp.record ?? null;
          current = { ...followUp, record: latestRecord };
          currentRecord = latestRecord;
          continue;
        }
        return;
      }

      this.#inFlight.delete(key);
      if (applied) return;

      const followUp = entry.queued;
      const latestRecord: ProviderRecord | null =
        this.#deps.getRecord?.(current.machine, current.entityId) ?? followUp?.record ?? null;
      if (!needsAutoCheck(latestRecord)) return;

      const nextVersion = latestRecord?.version ?? 0;
      if (nextVersion === expectedVersion) return;

      current = followUp ? { ...followUp, record: latestRecord } : { ...current, record: latestRecord };
      currentRecord = latestRecord;
    }
  }

  clearRejectedForMachine(machine: string): void {
    if (!machine) return;
    const prefix = `${machine}::`;
    for (const key of this.#rejectedVersion.keys()) {
      if (key.startsWith(prefix)) {
        this.#rejectedVersion.delete(key);
      }
    }
  }

  reset(): void {
    this.#completed.clear();
    this.#rejectedVersion.clear();
    this.#inFlight.clear();
  }
}

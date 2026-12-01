/**
 * Shared reactive ACP provider directory backed by the .NET Engine `providers` stream
 * and `machines/agents` catalog. Keeps provider state consistent across Settings, Projects,
 * Remote Connections, Rail filters, and Usage with zero provider-name branches.
 */

import {
  engineStreamStore,
  fetchMachineAgents,
  isSocketAbort,
  sendEngineCommand,
  type EngineCommandResultDto
} from '@/shared/api';
import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
import { createAbortScope, type AbortScope } from '@/shared/lib';
import {
  providerDisplayName,
  toProviderRecord,
  toProviderSignInOperation,
  type ProviderCatalogAgent,
  type ProviderRecord,
  type ProviderSignInOperation
} from './providerRecord';

function nextCommandId(prefix: string): string {
  return typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function'
    ? crypto.randomUUID()
    : `${prefix}-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
}

function nextOperationId(): string {
  return nextCommandId('signin').replaceAll('-', '');
}

class ProviderDirectoryStore {
  agentsByMachine = $state<Record<string, ProviderCatalogAgent[]>>({});
  error = $state<string | null>(null);
  #readScopes = new Map<string, AbortScope>();
  #checkScopes = new Map<string, AbortScope>();
  #commandScope = createAbortScope();
  #autoCheckedTargets = new Set<string>();

  get disabledIds(): ReadonlySet<string> {
    const raw = preferencesStore.get(PREFERENCE_KEYS.disabledProviders);
    if (!Array.isArray(raw)) return new Set();
    return new Set(raw.filter((id): id is string => typeof id === 'string' && id.trim().length > 0));
  }

  isEnabled(providerId: string): boolean {
    return !this.disabledIds.has(providerId);
  }

  async setEnabled(providerId: string, enabled: boolean): Promise<void> {
    const next = new Set(this.disabledIds);
    if (enabled) {
      next.delete(providerId);
    } else {
      next.add(providerId);
    }
    await preferencesStore.set(PREFERENCE_KEYS.disabledProviders, [...next].sort());
  }

  /**
   * Event-driven, zero-CPU lazy check: triggers `check_provider` at most once per
   * `(machine, entityId)` when no cached Engine probe (`checkedMs`) exists yet.
   */
  async ensureChecked(args: {
    entityId: string;
    machine: string;
    record?: ProviderRecord | null;
    signal?: AbortSignal;
  }): Promise<void> {
    if (!args.machine || !args.entityId) return;
    if (args.record && (args.record.checkedMs !== null || args.record.authState === 'checking')) {
      return;
    }
    const key = `${args.machine}::${args.entityId}`;
    if (this.#autoCheckedTargets.has(key)) return;
    this.#autoCheckedTargets.add(key);
    try {
      await this.checkProvider({
        entityId: args.entityId,
        machine: args.machine,
        expectedVersion: args.record?.version ?? 0,
        signal: args.signal
      });
    } catch {
      this.#autoCheckedTargets.delete(key);
    }
  }

  get list(): ProviderRecord[] {
    return engineStreamStore
      .topicItems('providers')
      .filter((item) => item.key.kind === 'provider')
      .map(toProviderRecord);
  }

  get signIns(): Record<string, unknown>[] {
    return engineStreamStore
      .topicItems('providers')
      .filter((item) => item.key.kind === 'sign_in')
      .map((item) => item.value);
  }

  get operations(): ProviderSignInOperation[] {
    const out: ProviderSignInOperation[] = [];
    for (const item of engineStreamStore.topicItems('providers')) {
      const op = toProviderSignInOperation(item);
      if (op) out.push(op);
    }
    return out;
  }

  forMachine(machine: string): ProviderRecord[] {
    return this.list.filter((record) => record.machine === machine);
  }

  operationFor(
    machine: string,
    provider: string,
    accountContext = '',
    preferredOperationId?: string | null
  ): ProviderSignInOperation | null {
    const matching = this.operations.filter(
      (op) =>
        op.machine === machine &&
        op.provider === provider &&
        op.accountContext === accountContext
    );
    if (matching.length === 0) return null;
    const active = matching.find((op) => op.active);
    if (active) return active;
    if (preferredOperationId) {
      const retained = matching.find((op) => op.id === preferredOperationId);
      if (retained) return retained;
    }
    return matching[matching.length - 1] ?? null;
  }

  displayNameFor(providerId: string): string {
    const trimmed = providerId.trim();
    if (!trimmed) return '';
    const record = this.list.find((entry) => entry.id === trimmed);
    if (record?.displayName) return record.displayName;
    for (const agents of Object.values(this.agentsByMachine)) {
      const match = agents.find((agent) => agent.id === trimmed);
      if (match?.name?.trim()) return match.name;
    }
    return providerDisplayName(trimmed);
  }

  watchMachine(machine: string): () => void {
    return engineStreamStore.watchScope({ machine, topic: 'providers', key: null });
  }

  async refreshAgents(machine = ''): Promise<ProviderCatalogAgent[]> {
    const key = machine || 'local';
    let scope = this.#readScopes.get(key);
    if (!scope) {
      scope = createAbortScope();
      this.#readScopes.set(key, scope);
    }
    const signal = scope.next();
    try {
      const res = await fetchMachineAgents(machine, { signal, key: `machines:agents:${key}` });
      if (signal.aborted) return [];
      const list = res.agents ?? [];
      this.agentsByMachine = { ...this.agentsByMachine, [key]: list };
      this.error = null;
      return list;
    } catch (err) {
      if (signal.aborted) return [];
      if (!isSocketAbort(err)) {
        this.error = err instanceof Error ? err.message : String(err);
      }
      return [];
    }
  }

  async checkProvider(args: {
    entityId: string;
    machine: string;
    expectedVersion?: number;
    signal?: AbortSignal;
  }): Promise<EngineCommandResultDto> {
    let signal = args.signal;
    if (!signal) {
      const key = `${args.machine}::${args.entityId}`;
      let scope = this.#checkScopes.get(key);
      if (!scope) {
        scope = createAbortScope();
        this.#checkScopes.set(key, scope);
      }
      signal = scope.next();
    }
    return await sendEngineCommand(
      {
        commandId: nextCommandId('check'),
        entityId: args.entityId,
        expectedVersion: args.expectedVersion ?? 0,
        epoch: 0,
        machine: args.machine,
        command: { kind: 'check_provider' }
      },
      { signal }
    );
  }

  async startSignIn(args: {
    machine: string;
    provider: string;
    accountContext?: string;
    methodId?: string | null;
    signal?: AbortSignal;
  }): Promise<{ operationId: string; result: EngineCommandResultDto }> {
    const signal = args.signal ?? this.#commandScope.next();
    const operationId = nextOperationId();
    const result = await sendEngineCommand(
      {
        commandId: nextCommandId('signin'),
        entityId: operationId,
        expectedVersion: 0,
        epoch: 0,
        machine: args.machine,
        command: {
          kind: 'start_sign_in',
          provider: args.provider,
          accountContext: args.accountContext ?? '',
          methodId: args.methodId ?? null,
          originNeedId: null
        }
      },
      { signal }
    );
    return { operationId, result };
  }

  async cancelSignIn(args: {
    machine: string;
    operationId: string;
    expectedVersion: number;
    signal?: AbortSignal;
  }): Promise<EngineCommandResultDto> {
    const signal = args.signal ?? this.#commandScope.next();
    return await sendEngineCommand(
      {
        commandId: nextCommandId('cancel-signin'),
        entityId: args.operationId,
        expectedVersion: args.expectedVersion,
        epoch: 0,
        machine: args.machine,
        command: { kind: 'cancel_sign_in' }
      },
      { signal }
    );
  }

  dispose(): void {
    for (const scope of this.#readScopes.values()) {
      scope.dispose();
    }
    this.#readScopes.clear();
    for (const scope of this.#checkScopes.values()) {
      scope.dispose();
    }
    this.#checkScopes.clear();
    this.#commandScope.dispose();
  }
}

export const providerDirectoryStore = new ProviderDirectoryStore();

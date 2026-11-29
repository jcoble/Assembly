/**
 * Shared reactive ACP provider directory backed by the .NET Engine `providers` stream
 * and `machines/agents` catalog. Keeps provider state consistent across Settings, Projects,
 * Remote Connections, Rail filters, and Usage with zero provider-name branches.
 */

import {
  engineStreamStore,
  fetchMachineAgents,
  isSocketAbort,
  sendEngineCommand
} from '@/shared/api';
import { createAbortScope, type AbortScope } from '@/shared/lib';
import {
  providerDisplayName,
  toProviderRecord,
  type ProviderCatalogAgent,
  type ProviderRecord
} from './providerRecord';

class ProviderDirectoryStore {
  agentsByMachine = $state<Record<string, ProviderCatalogAgent[]>>({});
  error = $state<string | null>(null);
  #readScopes = new Map<string, AbortScope>();
  #commandScope = createAbortScope();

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

  forMachine(machine: string): ProviderRecord[] {
    return this.list.filter((record) => record.machine === machine);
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
  }): Promise<void> {
    const signal = args.signal ?? this.#commandScope.next();
    const commandId =
      typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function'
        ? crypto.randomUUID()
        : `check-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
    await sendEngineCommand(
      {
        commandId,
        entityId: args.entityId,
        expectedVersion: args.expectedVersion ?? 0,
        epoch: 0,
        machine: args.machine,
        command: { kind: 'check_provider' }
      },
      { signal }
    );
  }

  dispose(): void {
    for (const scope of this.#readScopes.values()) {
      scope.dispose();
    }
    this.#readScopes.clear();
    this.#commandScope.dispose();
  }
}

export const providerDirectoryStore = new ProviderDirectoryStore();

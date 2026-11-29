/**
 * Shared reactive ACP provider directory backed by the .NET Engine `providers` stream
 * and `machines/agents` catalog. Keeps provider state consistent across Settings, Projects,
 * Remote Connections, Rail filters, and Usage with zero provider-name branches.
 */

import { engineStreamStore, fetchMachineAgents, isSocketAbort } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { toProviderRecord, type ProviderCatalogAgent, type ProviderRecord } from './providerRecord';

class ProviderDirectoryStore {
  agentsByMachine = $state<Record<string, ProviderCatalogAgent[]>>({});
  error = $state<string | null>(null);
  #reads = createAbortScope();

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

  watchMachine(machine: string): () => void {
    return engineStreamStore.watchScope({ machine, topic: 'providers', key: null });
  }

  async refreshAgents(machine = ''): Promise<ProviderCatalogAgent[]> {
    const signal = this.#reads.next();
    const key = machine || 'local';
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

  dispose(): void {
    this.#reads.dispose();
  }
}

export const providerDirectoryStore = new ProviderDirectoryStore();

/**
 * Reactive Svelte 5 facade over `EngineStreamCache`.
 * Domain queries (e.g. needs per session, subagent children, providers) live in `entities/*`.
 */

import { socketClient } from '../socket/socketClient';
import { EngineStreamCache } from './engineStreamCache.ts';
import type { EngineItem, EngineScope, EngineTopic } from './engineStreamKeys.ts';

const engineStreamCache = new EngineStreamCache({
  subscribeEngine: (options, listener) => socketClient.subscribeEngine(options, listener),
  fetchEntitiesPage: async (args, signal) =>
    await socketClient.call<{ items: Record<string, unknown>[]; next: string | null }>(
      'engine',
      'entities',
      args,
      { channel: 'bulk', signal }
    ),
  bulkGeneration: () => socketClient.bulkGeneration()
});

class EngineStreamStore {
  revision = $state<number>(0);

  watchScope(scope: EngineScope): () => void {
    return engineStreamCache.watch(scope, () => {
      this.revision += 1;
    });
  }

  items(scope: EngineScope): EngineItem[] {
    void this.revision;
    return engineStreamCache.getItems(scope);
  }

  topicItems(topic: EngineTopic): EngineItem[] {
    void this.revision;
    return engineStreamCache.getTopicItems(topic);
  }

  isLoaded(scope: EngineScope): boolean {
    void this.revision;
    return engineStreamCache.isScopeLoaded(scope);
  }

  get needCount(): number {
    return this.topicItems('needs_me').length;
  }

  get runCount(): number {
    return this.topicItems('runs').length;
  }
}

export const engineStreamStore = new EngineStreamStore();

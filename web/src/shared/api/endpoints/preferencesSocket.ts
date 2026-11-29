import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

/** Subscribes to the .NET `preferences` topic. */
export function subscribePreferences(listener: (event: TopicEvent<unknown>) => void): () => void {
  return socketClient.subscribe<unknown>('preferences', listener);
}

/** Persists a preference value via .NET `preferences/set` (keyed per preference). */
export async function setPreference(
  key: string,
  value: unknown,
  options: { signal?: AbortSignal } = {}
): Promise<void> {
  await socketClient.call('preferences', 'set', { key, value }, { key: `prefs:${key}`, signal: options.signal });
}

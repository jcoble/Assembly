import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

/** Subscribes to the 1 Hz .NET `clock` topic. */
export function subscribeClock(listener: (event: TopicEvent<unknown>) => void): () => void {
  return socketClient.subscribe<unknown>('clock', listener);
}

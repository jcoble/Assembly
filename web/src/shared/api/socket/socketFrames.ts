import type { CursorAt, EngineEvent, EngineTopic } from '../engine-stream/engineStreamKeys.ts';

export type SocketChannelKind = 'main' | 'bulk' | 'terminal';

export interface BackendBootstrap {
  url: string;
  bulkUrl: string;
  terminalUrl?: string;
  port: number;
  token: string;
}

export interface WelcomeInfo {
  protocol: number;
  machine: string;
  format: number;
  commit?: string | null;
  engine?: string | null;
  backendIdentity?: string | null;
  version?: string | null;
}

export type ConnectionStatus = 'waiting' | 'connecting' | 'connected' | 'disconnected' | 'refused';

export interface ConnectionSnapshot {
  status: ConnectionStatus;
  welcome: WelcomeInfo | null;
  error: string | null;
  port: number | null;
}

export interface TopicEntry<T = unknown> {
  key: string;
  item: T;
}

export type TopicEvent<T = unknown> =
  | { type: 'state'; seq: number | null; items: TopicEntry<T>[] }
  | { type: 'change'; key: string; item: T }
  | { type: 'error'; code: string; message: string };

export type EngineStreamFrame =
  | {
      type: 'snapshot';
      machine: string;
      through: number;
      items: Record<string, unknown>[];
      more: boolean;
      at: CursorAt | null;
    }
  | {
      type: 'events';
      machine: string;
      after: number;
      through: number;
      events: EngineEvent[];
      more: boolean;
      rows: Record<string, unknown>[] | null;
      at: CursorAt | null;
    }
  | { type: 'error'; code: string; message: string }
  | { type: 'reconnected' };

export interface EngineSubscribeOptions {
  topic: EngineTopic;
  key?: string | null;
  after?: number | null;
  at?: CursorAt | null;
  machine?: string | null;
}

export interface EngineSubscriptionHandle {
  ack: (after: number) => void;
  next: () => void;
  resubscribe: (after: number | null, at: CursorAt | null) => void;
  unsubscribe: () => void;
}

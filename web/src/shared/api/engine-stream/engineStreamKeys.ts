export type EngineTopic =
  | 'runs'
  | 'sessions'
  | 'needs_me'
  | 'messages'
  | 'prs'
  | 'usage'
  | 'providers'
  | 'mirror';

export interface EngineKey {
  machine: string;
  kind: string;
  id: string;
}

export function engineKeyId(key: EngineKey): string {
  return `${key.machine}::${key.kind}::${key.id}`;
}

export interface EngineScope {
  machine: string;
  topic: EngineTopic;
  key: string | null;
}

export function engineScopeId(scope: EngineScope): string {
  return `${scope.machine}::${scope.topic}::${scope.key ?? '*'}`;
}

export interface CursorAt {
  kind: string;
  id: string;
  version: number;
}

export interface EngineCursor {
  through: number;
  at: CursorAt | null;
}

export interface EngineItem<T = Record<string, unknown>> {
  key: EngineKey;
  version: number;
  value: T;
}

export interface EngineEvent {
  machine: string;
  seq: number;
  entityKind: string;
  entityId: string;
  version: number;
  [field: string]: unknown;
}

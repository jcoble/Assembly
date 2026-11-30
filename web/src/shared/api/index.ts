export { socketClient, type SocketCallOptions, type SocketSubscribeOptions } from './socket/socketClient';
export { socketConnectionStore } from './socket/socketConnectionStore.svelte';
export { SocketCallError, isSocketAbort, isSocketConnectionLost } from './socket/socketCallError.ts';
export { BackendGapError, backendGap } from './socket/backendGap.ts';
export type {
  BackendBootstrap,
  ConnectionSnapshot,
  ConnectionStatus,
  EngineStreamFrame,
  EngineSubscribeOptions,
  EngineSubscriptionHandle,
  SocketChannelKind,
  TopicEntry,
  TopicEvent,
  WelcomeInfo
} from './socket/socketFrames.ts';
export {
  engineKeyId,
  engineScopeId,
  type CursorAt,
  type EngineCursor,
  type EngineEvent,
  type EngineItem,
  type EngineKey,
  type EngineScope,
  type EngineTopic
} from './engine-stream/engineStreamKeys.ts';
export { engineStreamStore } from './engine-stream/engineStreamStore.svelte';
export {
  DEFAULT_BULK_CHUNK_BYTES,
  bytesToBase64,
  runChunkedUpload,
  type ChunkedUploadHooks
} from './bulk-transfer/bulkTransfer';
export * from './endpoints/clockSocket';
export * from './endpoints/preferencesSocket';
export * from './endpoints/sessionsSocket';
export * from './endpoints/machinesSocket';
export * from './endpoints/projectsSocket';
export * from './endpoints/providersSocket';
export * from './endpoints/updatesSocket';
export * from './endpoints/filesSocket';
export * from './endpoints/gitDto';
export * from './endpoints/gitSocket';
export * from './endpoints/gitOperationSocket';
export * from './endpoints/terminalSocket';
export * from './endpoints/processesSocket';
export * from './endpoints/workspacesSocket';
export * from './endpoints/workflowSocket';
export * from './endpoints/boardSocket';
export * from './endpoints/engineCommandSocket';
export * from './endpoints/engineUsageSocket';
export * from './endpoints/agentMailSocket';
export * from './endpoints/sourceIntelligenceSocket';
export * from './endpoints/notionSocket';
export * from './endpoints/githubSocket';
export * from './endpoints/phoneSocket';

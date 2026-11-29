export { default as RemoteConnections } from './ui/RemoteConnections.svelte';
export {
  buildSaveMachineArgs,
  canInstallRemoteBackend,
  DEFAULT_REMOTE_PORT,
  DEFAULT_REMOTE_TOKEN_FILE,
  hasRemoteUpdatesBehind,
  presentMachineStatus,
  type MachineStatusPresentation,
  type RemoteMachineDraft,
  type SaveMachineArgsResult,
  type SaveMachinePayload
} from './model/remoteMachineEdits';

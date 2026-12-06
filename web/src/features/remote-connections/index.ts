export { default as RemoteConnections } from './ui/RemoteConnections.svelte';
export { default as AddMachineModal } from './ui/AddMachineModal.svelte';
export { default as PairPhonePanel } from './ui/PairPhonePanel.svelte';
export { addMachineModalStore } from './model/addMachineModalStore.svelte';
export { pairingQrPayload, type PhoneDevice, type PhonePairing, type PhonePanel, type PhoneTarget } from './model/phonePairing';
export {
  buildSaveMachineArgs,
  canInstallRemoteBackend,
  DEFAULT_REMOTE_PORT,
  DEFAULT_REMOTE_TOKEN_FILE,
  hasRemoteUpdatesBehind,
  isHostNotInstalled,
  presentMachineStatus,
  type ExistingRemoteMachine,
  type MachineStatusPresentation,
  type RemoteMachineDraft,
  type SaveMachineArgsResult,
  type SaveMachinePayload
} from './model/remoteMachineEdits';

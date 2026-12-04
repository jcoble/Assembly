export {
  createSessionOverrideInvalidator,
  type SessionOverrideInvalidator
} from './model/sessionOverrideInvalidator';
export { default as AgentCwdFollowBanner } from './ui/AgentCwdFollowBanner.svelte';
export { default as OtherProjectPicker } from './ui/OtherProjectPicker.svelte';
export { default as WorkspaceTargetStrip } from './ui/WorkspaceTargetStrip.svelte';
export {
  buildOtherProjectGroups,
  describeOtherProjectReadOnlyReason,
  findSessionWorkingInFolder,
  formatWorktreeOptionLabel,
  otherProjectMachineLabel,
  otherProjectMiddleTruncatePath,
  otherProjectShortPath,
  resolveProjectIdForObservedFolder,
  type OtherProjectGroup,
  type OtherProjectOption,
  type OtherProjectOptionsContext
} from './model/otherProjectOptions';

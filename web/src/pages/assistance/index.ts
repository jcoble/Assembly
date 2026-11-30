export { default as AssistancePage } from './ui/AssistancePage.svelte';
export { default as AssistanceHost } from './ui/AssistanceHost.svelte';
export { default as AssistanceProposal } from './ui/AssistanceProposal.svelte';
export {
  assistanceState,
  beginAssistanceApply,
  beginAssistanceRequest,
  clearAssistance,
  requestBackendAssistance,
  setAssistanceError,
  showAssistanceProposal,
  toggleAssistancePatch
} from './model/assistanceStore.svelte.ts';
export {
  assistanceRecipeRegistry,
  createAssistanceRecipeRegistry,
  getAssistanceRecipe
} from './model/assistanceRecipeRegistry.ts';
export {
  captureAssistanceContext,
  hashAssistanceFacts,
  isAssistanceContextCurrent,
  isAssistanceContextExpired
} from './model/assistanceContext.ts';
export {
  createAssistanceAuditLog,
  redactAssistanceAuditText,
  restoreAssistanceAuditLog
} from './model/assistanceAudit.ts';
export {
  AssistanceRequestError,
  applySelectedAssistancePatches,
  cancelAssistanceRequest,
  createAssistanceService,
  requestAssistance
} from './model/assistanceService.ts';
export type {
  AssistanceContext,
  AssistanceFieldPatch,
  AssistanceProposal as AssistanceProposalModel,
  AssistanceRecipeDefinition,
  AssistanceRecipeId,
  AssistanceSurface
} from './model/assistanceTypes.ts';

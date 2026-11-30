/**
 * Typed frontend contracts for the WorkflowEngine snapshot.
 * Mirrors mac-command-bar's workflowTypes.ts and carries .NET Engine concurrency metadata
 * (`engineVersion`, `engineOwnerEpoch`, `engineStepId`, `receiptId`) for live `engine/command`.
 */

export interface WorkflowNodeUsageSnapshot {
  inputTokens?: number | null;
  outputTokens?: number | null;
  totalTokens?: number | null;
  usedTokens?: number | null;
  contextWindow?: number | null;
}

export type WorkflowRunState =
  | 'draft'
  | 'queued'
  | 'running'
  | 'waiting-approval'
  | 'waiting-input'
  | 'paused'
  | 'completed'
  | 'failed'
  | 'cancelled';

export type WorkflowNodeState =
  | 'blocked'
  | 'ready'
  | 'queued'
  | 'starting'
  | 'running'
  | 'waiting-approval'
  | 'waiting-input'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'skipped';

export type WorkflowLoopPhase =
  | 'draft'
  | 'scheduling'
  | 'planning'
  | 'implementing'
  | 'reviewing'
  | 'verifying'
  | 'approval'
  | 'completed'
  | 'failed'
  | 'cancelled';

export type WorkflowOutputContract =
  | 'ImplementationReceipt'
  | 'PullRequestReceipt'
  | 'PullRequestMergeReceipt'
  | 'ReviewReceipt'
  | 'SpecReceipt'
  | 'SpecComplianceReceipt'
  | 'VerificationReceipt'
  | 'PlanReceipt';

export type WorkflowProvenance = 'provider-native' | 'workflow';

export interface WorkflowDefinitionV1 {
  version: number;
  id: string;
  name: string;
  description: string;
  trigger: unknown;
  limits?: Record<string, unknown>;
  inputs: unknown[];
  roles: AgentRoleDefinition[];
  nodes: WorkflowNodeDefinition[];
  edges: WorkflowEdge[];
  concurrency: WorkflowConcurrencyPolicy;
  budgets: WorkflowBudgetPolicy;
  completion: WorkflowCompletionPolicy;
}

export interface AgentRoleDefinition {
  id: string;
  name: string;
  purpose: string;
  providerPolicy: ProviderSelectionPolicy;
  modelPolicy: ConfigSelectionPolicy;
  effortPolicy: ConfigSelectionPolicy;
  permissionPolicy: ConfigSelectionPolicy;
  promptTemplateId: string;
  outputContract: WorkflowOutputContract;
  workspacePolicy: WorkflowWorkspacePolicy;
  retryPolicy: WorkflowRetryPolicy;
}

export interface WorkflowNodeDefinition {
  id: string;
  title: string;
  roleId: string;
  step?: Record<string, unknown>;
  dependsOn: string[];
  condition: unknown | null;
  fanOut: unknown | null;
  approvalGate: WorkflowApprovalGate | null;
  timeoutSeconds: number;
  maxAttempts: number;
}

export interface WorkflowEdge {
  from: string;
  to: string;
}

export interface WorkflowApprovalGate {
  id: string;
  prompt: string;
}

export interface ProviderSelectionPolicy {
  provider: string;
  allowedProviders: string[];
}

export interface ConfigSelectionPolicy {
  value: string | null;
  overrides: Record<string, string>;
}

export type WorkflowWorkspacePolicy =
  | { kind: 'read-only-current' }
  | { kind: 'shared-current'; fileAllowList: string[] }
  | { kind: 'dedicated-existing'; worktreeId: string }
  | { kind: 'dedicated-new'; branchTemplate: string }
  | { kind: 'none' };

export interface WorkflowRetryPolicy {
  maxAttempts: number;
  retryableCodes: string[];
}

export interface WorkflowConcurrencyPolicy {
  global: number;
  workflow: number;
  providers: Record<string, number>;
}

export interface WorkflowBudgetPolicy {
  maximumActiveAgents: number;
  maximumChildDepth: number;
  maximumAttemptsPerNode: number;
  maximumWallTimeSeconds: number;
  maximumTokens: number | null;
  maximumToolTerminals: number;
  maximumWorktrees: number;
}

export interface WorkflowCompletionPolicy {
  cancelDescendantsOnFailure: boolean;
}

export interface WorkflowArtifactRef {
  id: string;
  kind: string;
  path: string | null;
  url: string | null;
  digest: string | null;
}

export interface WorkflowGateRecord {
  id: string;
  nodeRunId: string;
  approved: boolean | null;
  structuredInput: unknown | null;
}

export interface WorkflowFailure {
  code: string;
  message: string;
  budget: string | null;
}

export interface WorkflowNodeRunRecord {
  id: string;
  nodeId: string;
  /** Underlying .NET Engine `engine_step.id` (distinct from `definition_key` / `nodeId`). */
  engineStepId?: string;
  /** Optional .NET Engine `receipt_id` for reading full receipt details. */
  receiptId?: string | null;
  /** Underlying .NET Engine `engine_step.kind` (`gate`, `command`, `agent`, `review`, ...). */
  stepKind?: string;
  /** Whether a `scope_required` waiting step already has scope confirmation granted. */
  scopeGranted?: boolean;
  roleId: string;
  state: WorkflowNodeState;
  attempt: number;
  depth: number;
  ownedId: string;
  provider: string;
  providerInstanceId: string | null;
  startedAtMs: number | null;
  finishedAtMs: number | null;
  outputContract: WorkflowOutputContract;
  structuredOutput: unknown | null;
  artifacts: WorkflowArtifactRef[];
  gate: WorkflowGateRecord | null;
  leaseId: string | null;
  failure: WorkflowFailure | null;
  usage: WorkflowNodeUsageSnapshot | null;
}

export interface WorkflowHistoryRow {
  sequence: number;
  timestampMs: number;
  kind: string;
  nodeId: string | null;
  attempt: number | null;
  ownedId: string | null;
  status: string | null;
  commands: { command: string; exitCode: number | null }[];
  findingCount: number | null;
  verdict: string | null;
  files: string[];
  answer: {
    step: string;
    decision: string;
    reply: string | null;
    by?: 'owner' | 'orchestrator';
    why?: string | null;
  } | null;
  gateApproved: boolean | null;
}

export interface WorkflowRunRecord {
  id: string;
  workflowId: string;
  definition: WorkflowDefinitionV1;
  state: WorkflowRunState;
  phase: WorkflowLoopPhase;
  inputSnapshot: unknown;
  inputHash: string;
  createdAtMs: number;
  updatedAtMs: number;
  nodes: WorkflowNodeRunRecord[];
  tokensUsed: number;
  toolTerminalsUsed: number;
  worktreesAllocated: number;
  lastSequence: number;
  /** .NET Engine concurrency metadata for `engine/command`. */
  engineVersion?: number;
  engineOwnerEpoch?: number;
  engineMachine?: string;
}

export interface WorkflowTaskSnapshot {
  key: string;
  title: string;
  body: string;
}

export interface CreateWorkflowRunDto {
  repoRoot: string;
  workflowPath: string;
  task: WorkflowTaskSnapshot;
  input: Record<string, unknown>;
  idempotencyKey: string;
  projectId?: string | null;
  ownerSessionId?: string | null;
}

export type WorkflowPauseDecision = 'approve' | 'deny' | 'retry' | 'continue' | 'stop';

export interface WorkflowWaitingAction {
  decision: WorkflowPauseDecision;
  label: string;
  primary?: boolean;
}

export interface AnswerWorkflowPauseDto {
  runId: string;
  nodeId: string;
  decision: WorkflowPauseDecision;
  reply: string | null;
  idempotencyKey: string;
  engineStepId?: string;
  stepKind?: string;
  outcomeReason?: string | null;
  scopeGranted?: boolean;
  expectedVersion?: number;
  epoch?: number;
}

export interface WorkflowRunIdempotencyDto {
  runId: string;
  idempotencyKey: string;
  expectedVersion?: number;
  epoch?: number;
}

export interface WorkflowNodeIdempotencyDto extends WorkflowRunIdempotencyDto {
  nodeId: string;
  engineStepId?: string;
}

export interface ApproveWorkflowGateDto extends WorkflowNodeIdempotencyDto {
  approval: { approved: boolean; [key: string]: unknown };
}

export type StartWorkflowRunDto = WorkflowRunIdempotencyDto;
export type PauseWorkflowRunDto = WorkflowRunIdempotencyDto;
export type ResumeWorkflowRunDto = WorkflowRunIdempotencyDto;
export type CancelWorkflowRunDto = WorkflowRunIdempotencyDto;
export type RetryWorkflowNodeDto = WorkflowNodeIdempotencyDto;

export type WorkflowFilter = 'all' | 'active' | 'waiting' | 'failed' | 'completed';

export interface WorkflowStepFacts {
  commands: { command: string; exitCode: number | null; lastLines: string }[];
  verdict: string | null;
  findings: string[];
  prUrl: string | null;
}

export function workflowStepFacts(node: Pick<WorkflowNodeRunRecord, 'structuredOutput'>): WorkflowStepFacts {
  const output = (node.structuredOutput ?? {}) as Record<string, unknown>;
  const commands = Array.isArray(output.commands) ? (output.commands as Record<string, unknown>[]) : [];
  return {
    commands: commands.map((command) => ({
      command: String(command.command ?? ''),
      exitCode: typeof command.exitCode === 'number' ? command.exitCode : null,
      lastLines: String(command.output ?? '')
        .split('\n')
        .filter((line, index, lines) => index < lines.length - 1 || line !== '')
        .slice(-5)
        .join('\n')
    })),
    verdict: typeof output.verdict === 'string' ? output.verdict : null,
    findings: Array.isArray(output.findings)
      ? output.findings.map((finding) =>
          finding && typeof finding === 'object'
            ? `${(finding as Record<string, unknown>).path_line ?? ''}: ${(finding as Record<string, unknown>).text ?? ''}`
            : String(finding)
        )
      : [],
    prUrl: typeof output.url === 'string' && output.url ? output.url : null
  };
}

export function workflowErrorText(error: unknown): string {
  const text = error instanceof Error ? error.message : String(error);
  try {
    const { kind, detail } = JSON.parse(text) as { kind?: unknown; detail?: unknown };
    if (typeof kind !== 'string') return text;
    if (typeof detail === 'string') return detail;
    const message = (detail as { message?: unknown } | null)?.message;
    return typeof message === 'string' ? message : text;
  } catch {
    return text;
  }
}

export interface WorkflowUsageRow {
  nodeRunId: string;
  model: string;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheWriteTokens: number;
  reportedCostMicros: number | null;
  estimatedCostMicros: number | null;
}

export interface WorkflowOwnerInboxStep {
  machine: string;
  runId: string;
  nodeId: string;
  engineStepId: string;
  engineRunVersion: number;
  engineOwnerEpoch: number;
  stepKind: string;
  outcomeReason: string | null;
  scopeGranted: boolean;
  state: 'waiting-approval' | 'waiting-input';
  workflowName: string | null;
  taskKey: string | null;
  reason: string | null;
  ownedId: string | null;
}

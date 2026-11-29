/**
 * Pure mappers from .NET Engine workflow wire projections (`workflow/runs`, `workflow/run`,
 * `workflow/history`, `workflow/receipt`, Engine `runs` & `needs_me` streams) to `WorkflowRunRecord`.
 */
import type { EngineItem } from '@/shared/api';
import type { WorkflowReviewReport } from './workflowCloseupProjection';
import type {
  WorkflowHistoryRow,
  WorkflowLoopPhase,
  WorkflowNodeDefinition,
  WorkflowNodeRunRecord,
  WorkflowNodeState,
  WorkflowOwnerInboxStep,
  WorkflowPauseDecision,
  WorkflowRunRecord,
  WorkflowRunState,
  WorkflowWaitingAction
} from './workflowRecords';

const RETRYABLE_WAITING_REASONS = new Set(['session_lost', 'timed_out', 'interrupted', 'command_uncertain']);

export interface WorkflowRunPageResponse {
  run?: unknown;
  steps?: unknown;
  next?: unknown;
}

/**
 * Reads every step page of a `.NET` `workflow/run` response following `next` cursors until
 * exhaustion, deduplicating step IDs, stopping on non-advancing cursors, and honoring `AbortSignal`.
 */
export async function collectWorkflowRunPages(
  fetchPage: (after: string | undefined) => Promise<WorkflowRunPageResponse>,
  signal?: AbortSignal
): Promise<{ run: Record<string, unknown> | null; steps: Record<string, unknown>[] } | null> {
  let after: string | undefined;
  const seenCursors = new Set<string>();
  const seenStepIds = new Set<string>();
  const steps: Record<string, unknown>[] = [];
  let latestRun: Record<string, unknown> | null = null;

  while (true) {
    if (signal?.aborted) return null;
    const page = await fetchPage(after);
    if (signal?.aborted) return null;
    if (page.run && typeof page.run === 'object') {
      latestRun = page.run as Record<string, unknown>;
    }
    const pageSteps = Array.isArray(page.steps) ? (page.steps as Record<string, unknown>[]) : [];
    for (const step of pageSteps) {
      const sid = typeof step?.id === 'string' ? step.id : '';
      if (sid) {
        if (seenStepIds.has(sid)) continue;
        seenStepIds.add(sid);
      }
      steps.push(step);
    }
    const next = typeof page.next === 'string' && page.next.length > 0 ? page.next : null;
    if (!next || seenCursors.has(next)) break;
    seenCursors.add(next);
    after = next;
  }

  return { run: latestRun, steps };
}

/**
 * Returns only the waiting-step actions supported by `.NET` `WorkflowControlTransitions.StepControl`.
 */
export function supportedWorkflowWaitingActions(step: {
  stepKind?: string | null;
  outcomeReason?: string | null;
  scopeGranted?: boolean;
}): WorkflowWaitingAction[] {
  if (step.stepKind === 'gate') {
    return [{ decision: 'approve', label: 'Approve', primary: true }];
  }
  if (step.stepKind === 'command' && step.outcomeReason === 'policy') {
    return [
      { decision: 'approve', label: 'Allow once', primary: true },
      { decision: 'deny', label: 'Deny' },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  if (step.outcomeReason && RETRYABLE_WAITING_REASONS.has(step.outcomeReason)) {
    return [
      { decision: 'retry', label: 'Retry', primary: true },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  if (step.outcomeReason === 'scope_required' && step.scopeGranted) {
    return [
      { decision: 'continue', label: 'Continue', primary: true },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  return [{ decision: 'stop', label: 'Stop' }];
}

/**
 * Builds the `.NET` `engine/command` payload for a waiting workflow step, rejecting unsupported
 * transitions instead of submitting invalid `approve` decisions for agent recovery waits.
 */
export function buildWorkflowStepDecisionCommand(params: {
  stepId: string;
  stepKind?: string | null;
  outcomeReason?: string | null;
  scopeGranted?: boolean;
  decision: WorkflowPauseDecision;
  reply?: string | null;
}): Record<string, unknown> {
  const { stepId, stepKind, outcomeReason, scopeGranted, decision, reply = null } = params;
  if (decision === 'stop') {
    return { kind: 'cancel_run' };
  }
  const canApproveOrDeny = stepKind === 'gate' || (stepKind === 'command' && outcomeReason === 'policy');
  if (decision === 'approve' || decision === 'deny') {
    if (!canApproveOrDeny) {
      throw new Error(
        `Decision "${decision}" is not supported for waiting step (${stepKind ?? 'unknown'}/${outcomeReason ?? 'unknown'}).`
      );
    }
    return { kind: 'decide_workflow_step', stepId, decision, reply };
  }
  if (decision === 'retry') {
    if (!outcomeReason || !RETRYABLE_WAITING_REASONS.has(outcomeReason)) {
      throw new Error(
        `Decision "retry" is not supported for waiting step (${stepKind ?? 'unknown'}/${outcomeReason ?? 'unknown'}).`
      );
    }
    return { kind: 'decide_workflow_step', stepId, decision: 'retry', reply };
  }
  if (decision === 'continue') {
    if (outcomeReason !== 'scope_required' || !scopeGranted) {
      throw new Error(
        `Decision "continue" is not supported for waiting step (${stepKind ?? 'unknown'}/${outcomeReason ?? 'unknown'}).`
      );
    }
    return { kind: 'decide_workflow_step', stepId, decision: 'continue', reply };
  }
  throw new Error(`Unsupported workflow decision: ${String(decision)}`);
}

function str(v: unknown, fallback = ''): string {
  return typeof v === 'string' ? v : fallback;
}

function nullableStr(v: unknown): string | null {
  return typeof v === 'string' && v.length > 0 ? v : null;
}

function num(v: unknown, fallback = 0): number {
  return typeof v === 'number' && Number.isFinite(v) ? v : fallback;
}

function nullableNum(v: unknown): number | null {
  return typeof v === 'number' && Number.isFinite(v) ? v : null;
}

export function mapEngineStepState(rawState: string, kind: string): WorkflowNodeState {
  switch (rawState) {
    case 'succeeded':
    case 'completed':
      return 'completed';
    case 'running':
      return 'running';
    case 'waiting':
      return kind === 'gate' ? 'waiting-approval' : 'waiting-input';
    case 'failed':
      return 'failed';
    case 'cancelled':
      return 'cancelled';
    case 'skipped':
      return 'skipped';
    case 'pending':
      return 'queued';
    default:
      return 'blocked';
  }
}

export function mapEngineRunState(
  rawState: string,
  paused: boolean,
  steps: readonly WorkflowNodeRunRecord[]
): WorkflowRunState {
  if (rawState === 'succeeded' || rawState === 'completed') return 'completed';
  if (rawState === 'failed') return 'failed';
  if (rawState === 'cancelled') return 'cancelled';
  if (rawState === 'needs_me' || steps.some((s) => s.state === 'waiting-approval')) return 'waiting-approval';
  if (steps.some((s) => s.state === 'waiting-input')) return 'waiting-input';
  if (paused) return 'paused';
  if (rawState === 'queued') return 'queued';
  return 'running';
}

export function mapEngineLoopPhase(stage: string | null, state: WorkflowRunState): WorkflowLoopPhase {
  if (state === 'completed') return 'completed';
  if (state === 'failed') return 'failed';
  if (state === 'cancelled') return 'cancelled';
  if (state === 'waiting-approval') return 'approval';
  const s = (stage ?? '').toLowerCase();
  if (s.includes('plan') || s.includes('spec')) return 'planning';
  if (s.includes('review')) return 'reviewing';
  if (s.includes('check') || s.includes('verif') || s.includes('proof')) return 'verifying';
  if (s.includes('build') || s.includes('impl')) return 'implementing';
  return 'scheduling';
}

export function mapEngineRunAndSteps(
  rawRun: Record<string, unknown>,
  rawSteps: readonly Record<string, unknown>[]
): WorkflowRunRecord {
  const id = str(rawRun.id);
  const title = str(rawRun.title, id);
  const definitionPath = str(rawRun.definitionPath, 'workflow.yml');
  const workflowName = definitionPath.split('/').at(-1)?.replace(/\.ya?ml$/i, '') || title;
  const createdAtMs = num(rawRun.createdMs, Date.now());
  const updatedAtMs = num(rawRun.updatedMs, createdAtMs);
  const version = num(rawRun.version, 1);
  const ownerEpoch = num(rawRun.ownerEpoch, 0);
  const machine = str(rawRun.machine, 'local');
  const ownerSessionId = nullableStr(rawRun.ownerSessionId);
  const paused = rawRun.paused === true;

  const stepIdToKey = new Map<string, string>();
  for (const step of rawSteps) {
    const sId = str(step.id);
    const key = str(step.definitionKey, str(step.name, sId));
    if (sId) stepIdToKey.set(sId, key);
  }

  const nodeDefs: WorkflowNodeDefinition[] = [];
  const nodeRuns: WorkflowNodeRunRecord[] = [];
  const edges: { from: string; to: string }[] = [];

  for (const step of rawSteps) {
    const engineStepId = str(step.id);
    const key = str(step.definitionKey, str(step.name, engineStepId));
    const kind = str(step.kind, 'agent');
    const state = mapEngineStepState(str(step.state, 'pending'), kind);
    const depsRaw = Array.isArray(step.dependencies) ? (step.dependencies as Record<string, unknown>[]) : [];
    const dependsOn = depsRaw
      .map((dep) => stepIdToKey.get(str(dep.id)) ?? str(dep.id))
      .filter(Boolean);

    for (const dep of dependsOn) {
      edges.push({ from: dep, to: key });
    }

    const label =
      state === 'completed'
        ? str(step.labelPast, str(step.name, key))
        : str(step.labelPresent, str(step.name, key));

    const stepMeta: Record<string, unknown> = {};
    if (kind === 'command') stepMeta.run = true;
    if (kind === 'review') stepMeta.review = { of: dependsOn[0] ?? 'build' };
    if (kind === 'agent') stepMeta.agent = {};

    nodeDefs.push({
      id: key,
      title: label,
      roleId: kind,
      step: stepMeta,
      dependsOn,
      condition: null,
      fanOut: null,
      approvalGate: kind === 'gate' ? { id: engineStepId, prompt: str(step.detail, 'Approve this step?') } : null,
      timeoutSeconds: 1800,
      maxAttempts: num(step.maxAttempts, 3)
    });

    const outcomeReason = nullableStr(step.outcomeReason) ?? nullableStr(step.explanation);
    const structuredOutput: Record<string, unknown> = {};
    if (rawRun.branch) structuredOutput.branch = rawRun.branch;
    if (rawRun.worktree) structuredOutput.worktree = rawRun.worktree;
    if (rawRun.workHead) structuredOutput.commit = rawRun.workHead;

    nodeRuns.push({
      id: `${id}:${key}`,
      nodeId: key,
      engineStepId,
      receiptId: nullableStr(step.receiptId),
      stepKind: kind,
      scopeGranted: step.scopeGranted === true,
      roleId: kind,
      state,
      attempt: Math.max(1, num(step.attempt, 1)),
      depth: 0,
      ownedId: nullableStr(step.sessionId) ?? ownerSessionId ?? '',
      provider: kind === 'command' || kind === 'gate' ? '' : str(step.result, kind),
      providerInstanceId: null,
      startedAtMs: nullableNum(step.startedMs),
      finishedAtMs: nullableNum(step.endedMs),
      outputContract:
        kind === 'review'
          ? 'ReviewReceipt'
          : kind === 'command'
            ? 'VerificationReceipt'
            : 'ImplementationReceipt',
      structuredOutput,
      artifacts: [],
      gate:
        kind === 'gate'
          ? {
              id: engineStepId,
              nodeRunId: `${id}:${key}`,
              approved: state === 'completed' ? true : state === 'failed' ? false : null,
              structuredInput: null
            }
          : null,
      leaseId: null,
      failure:
        state === 'failed' || (state === 'waiting-input' && outcomeReason)
          ? { code: str(step.outcomeReason, 'failed'), message: outcomeReason ?? 'Step failed', budget: null }
          : null,
      usage: null
    });
  }

  const runState = mapEngineRunState(str(rawRun.state, 'running'), paused, nodeRuns);

  return {
    id,
    workflowId: definitionPath,
    definition: {
      version: 1,
      id: definitionPath,
      name: workflowName,
      description: str(rawRun.request),
      trigger: null,
      inputs: [],
      roles: [],
      nodes: nodeDefs,
      edges,
      concurrency: { global: 4, workflow: 2, providers: {} },
      budgets: {
        maximumActiveAgents: 4,
        maximumChildDepth: 2,
        maximumAttemptsPerNode: 3,
        maximumWallTimeSeconds: 3600,
        maximumTokens: null,
        maximumToolTerminals: 4,
        maximumWorktrees: 4
      },
      completion: { cancelDescendantsOnFailure: false }
    },
    state: runState,
    phase: mapEngineLoopPhase(nullableStr(rawRun.stage), runState),
    inputSnapshot: {
      task: { key: null, title },
      started_by: ownerSessionId,
      cwd: nullableStr(rawRun.projectRoot) ?? nullableStr(rawRun.worktree) ?? ''
    },
    inputHash: str(rawRun.definitionHash),
    createdAtMs,
    updatedAtMs,
    nodes: nodeRuns,
    tokensUsed: 0,
    toolTerminalsUsed: 0,
    worktreesAllocated: rawRun.worktree ? 1 : 0,
    lastSequence: version,
    engineVersion: version,
    engineOwnerEpoch: ownerEpoch,
    engineMachine: machine
  };
}

export function mapEngineHistoryItems(
  rawItems: readonly Record<string, unknown>[],
  stepIdToKey: ReadonlyMap<string, string>
): WorkflowHistoryRow[] {
  return rawItems.map((row) => {
    const body = (row.body && typeof row.body === 'object' ? row.body : {}) as Record<string, unknown>;
    const rawStepId = nullableStr(row.stepId);
    const nodeId = rawStepId ? (stepIdToKey.get(rawStepId) ?? rawStepId) : null;
    const kind = str(row.kind, 'event');
    const decision = nullableStr(body.decision);
    const reply = nullableStr(body.reply);
    return {
      sequence: num(row.historySeq, num(row.version, 0)),
      timestampMs: num(row.atMs, Date.now()),
      kind,
      nodeId,
      attempt: nullableNum(row.attempt),
      ownedId: nullableStr(body.sessionId),
      status: nullableStr(body.state),
      commands: Array.isArray(body.commands)
        ? (body.commands as Record<string, unknown>[]).map((c) => ({
            command: str(c.command),
            exitCode: nullableNum(c.exitCode)
          }))
        : [],
      findingCount: nullableNum(body.findingCount),
      verdict: nullableStr(body.verdict),
      files: Array.isArray(body.files) ? body.files.map(String) : [],
      answer: decision ? { step: nodeId ?? '', decision, reply } : null,
      gateApproved: typeof body.approved === 'boolean' ? body.approved : null
    };
  });
}

export function mapEngineReceiptToReviewReport(
  runId: string,
  nodeId: string,
  attempt: number,
  rawReceipt: Record<string, unknown>
): WorkflowReviewReport {
  const receipt = (rawReceipt.receipt && typeof rawReceipt.receipt === 'object'
    ? rawReceipt.receipt
    : {}) as Record<string, unknown>;
  const sections = Array.isArray(rawReceipt.sections)
    ? (rawReceipt.sections as Record<string, unknown>[])
    : [];
  let verdict: string | null = null;
  const findings: string[] = [];
  for (const sec of sections) {
    const name = str(sec.section);
    if (name === 'verdict' && typeof sec.value === 'string') {
      verdict = sec.value;
    } else if (name === 'findings' && sec.type === 'string' && typeof sec.value === 'string') {
      findings.push(sec.value);
    }
  }
  return {
    attemptId: `${runId}:${nodeId}:${attempt}`,
    report: { verdict, findings },
    atMs: num(receipt.updatedMs, num(receipt.createdMs, Date.now()))
  };
}

export function extractOwnerInboxSteps(
  runItems: readonly EngineItem[],
  needItems: readonly EngineItem[]
): WorkflowOwnerInboxStep[] {
  const runsByKey = new Map<string, EngineItem>();
  const steps: EngineItem[] = [];
  for (const item of runItems) {
    if (item.key.kind === 'run') runsByKey.set(`${item.key.machine}::${item.key.id}`, item);
    else if (item.key.kind === 'step') steps.push(item);
  }
  const openNeedByStep = new Map<string, EngineItem>();
  for (const need of needItems) {
    if (need.value.state !== 'open') continue;
    const runId = nullableStr(need.value.runId);
    const stepId = nullableStr(need.value.stepId);
    if (runId && stepId) openNeedByStep.set(`${need.key.machine}::${runId}::${stepId}`, need);
  }

  const out: WorkflowOwnerInboxStep[] = [];
  for (const step of steps) {
    const sv = step.value;
    const runId = str(sv.runId);
    if (!runId) continue;
    const runItem = runsByKey.get(`${step.key.machine}::${runId}`);
    const runState = str(runItem?.value.state);
    if (runState === 'succeeded' || runState === 'failed' || runState === 'cancelled') continue;
    if (sv.needsOwner !== true && sv.state !== 'waiting') continue;
    const kind = str(sv.kind, 'gate');
    const need = openNeedByStep.get(`${step.key.machine}::${runId}::${step.key.id}`);
    out.push({
      machine: step.key.machine,
      runId,
      nodeId: str(sv.definitionKey, str(sv.name, step.key.id)),
      engineStepId: step.key.id,
      engineRunVersion: runItem?.version ?? 0,
      engineOwnerEpoch: num(runItem?.value.ownerEpoch, 0),
      stepKind: kind,
      outcomeReason: nullableStr(sv.outcomeReason),
      scopeGranted: sv.scopeGranted === true,
      state: kind === 'gate' ? 'waiting-approval' : 'waiting-input',
      workflowName: nullableStr(runItem?.value.title),
      taskKey: null,
      reason:
        nullableStr(need?.value.text) ??
        nullableStr(sv.explanation) ??
        nullableStr(sv.outcomeReason) ??
        nullableStr(sv.detail),
      ownedId: nullableStr(sv.sessionId) ?? nullableStr(runItem?.value.ownerSessionId)
    });
  }
  return out;
}

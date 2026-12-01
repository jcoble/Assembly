/**
 * Live .NET WebSocket client for Workflows (`workflow/*`, `engine/command`, `engine/usage`).
 */
import {
  engineStreamStore,
  fetchEngineUsage,
  fetchWorkflowDefinitions,
  fetchWorkflowHistory,
  fetchWorkflowRun,
  fetchWorkflowRuns,
  sendEngineCommand,
  socketClient,
  socketConnectionStore
} from '@/shared/api';
import { parseRemoteWorkspacePath } from '@/shared/lib';
import type { WorkflowReviewReport } from '../model/workflowCloseupProjection';
import {
  buildWorkflowStepDecisionCommand,
  collectWorkflowRunPages,
  extractOwnerInboxSteps,
  mapEngineHistoryItems,
  mapEngineReceiptToReviewReport,
  mapEngineRunAndSteps,
  type WorkflowRunPageResponse
} from '../model/workflowEngineMapper';
import type {
  AnswerWorkflowPauseDto,
  ApproveWorkflowGateDto,
  CancelWorkflowRunDto,
  CreateWorkflowRunDto,
  PauseWorkflowRunDto,
  ResumeWorkflowRunDto,
  RetryWorkflowNodeDto,
  StartWorkflowRunDto,
  WorkflowHistoryRow,
  WorkflowOwnerInboxStep,
  WorkflowRunRecord,
  WorkflowUsageRow
} from '../model/workflowRecords';

function resolveTargetMachine(machine: string | null | undefined): string | undefined {
  const local = socketConnectionStore.localEngineMachine;
  if (!machine || machine === 'local' || machine === local) return undefined;
  return machine;
}

/** Projects runs + steps immediately from live Engine `runs` stream, enriched via `workflow/runs` + `workflow/run`. */
export function snapshotWorkflowRunsFromStream(machine: string | null = null): WorkflowRunRecord[] {
  const local = socketConnectionStore.localEngineMachine;
  const target = machine && machine !== 'local' ? machine : local;
  const items = engineStreamStore.topicItems('runs');
  const runs = items.filter((item) => item.key.kind === 'run' && (!target || item.key.machine === target));
  const stepsByRun = new Map<string, Record<string, unknown>[]>();
  for (const item of items) {
    if (item.key.kind !== 'step') continue;
    const runId = typeof item.value.runId === 'string' ? item.value.runId : '';
    if (!runId) continue;
    const key = `${item.key.machine}::${runId}`;
    const list = stepsByRun.get(key);
    if (list) list.push(item.value);
    else stepsByRun.set(key, [item.value]);
  }
  return runs.map((run) =>
    mapEngineRunAndSteps(run.value, stepsByRun.get(`${run.key.machine}::${run.key.id}`) ?? [])
  );
}

export async function listWorkflowRuns(
  machine: string | null = null,
  signal?: AbortSignal,
  callKey = 'workflow:runs'
): Promise<WorkflowRunRecord[]> {
  const target = resolveTargetMachine(machine);
  const page = await fetchWorkflowRuns({ limit: 100, machine: target }, { signal, key: callKey });
  if (signal?.aborted) return [];
  const rawRuns = Array.isArray(page.items) ? (page.items as Record<string, unknown>[]) : [];
  if (rawRuns.length === 0) {
    return snapshotWorkflowRunsFromStream(machine);
  }
  const detailed = await Promise.all(
    rawRuns.map(async (rawRun) => {
      const runId = typeof rawRun.id === 'string' ? rawRun.id : '';
      if (!runId) return null;
      try {
        const collected = await collectWorkflowRunPages(
          (after) => fetchWorkflowRun({ runId, after, machine: target }, { signal }),
          signal
        );
        if (!collected) return null;
        return mapEngineRunAndSteps(collected.run ?? rawRun, collected.steps);
      } catch {
        return mapEngineRunAndSteps(rawRun, []);
      }
    })
  );
  return detailed.filter((run): run is WorkflowRunRecord => run !== null);
}

export async function fetchSingleWorkflowRun(
  runId: string,
  machine: string | null = null,
  signal?: AbortSignal
): Promise<WorkflowRunRecord | null> {
  const target = resolveTargetMachine(machine);
  const collected = await collectWorkflowRunPages(
    (after) => fetchWorkflowRun({ runId, after, machine: target }, { signal, key: `workflow:run:${runId}` }),
    signal
  );
  if (signal?.aborted || !collected || !collected.run) return null;
  return mapEngineRunAndSteps(collected.run, collected.steps);
}

export async function listWorkflowRunHistory(
  machine: string | null,
  run: WorkflowRunRecord,
  signal: AbortSignal
): Promise<WorkflowHistoryRow[]> {
  const target = resolveTargetMachine(machine);
  const page = await fetchWorkflowHistory({ runId: run.id, limit: 200, machine: target }, { signal });
  if (signal.aborted) return [];
  const items = Array.isArray(page.items) ? (page.items as Record<string, unknown>[]) : [];
  const stepIdToKey = new Map<string, string>();
  for (const node of run.nodes) {
    if (node.engineStepId) stepIdToKey.set(node.engineStepId, node.nodeId);
  }
  return mapEngineHistoryItems(items, stepIdToKey);
}

export async function listWorkflowDefinitionPaths(
  projectId: string | null,
  machine: string | null = null,
  signal?: AbortSignal
): Promise<string[]> {
  if (!projectId) return [];
  const target = resolveTargetMachine(machine);
  const page = await fetchWorkflowDefinitions({ project: projectId, limit: 50, machine: target }, { signal });
  if (signal?.aborted) return [];
  const items = Array.isArray(page.items) ? (page.items as Record<string, unknown>[]) : [];
  return items
    .map((item) => (typeof item.path === 'string' ? item.path : ''))
    .filter(Boolean);
}

async function resolveRunVersionAndEpoch(
  runId: string,
  machine: string | null,
  providedVersion?: number,
  providedEpoch?: number
): Promise<{ version: number; epoch: number }> {
  if (typeof providedVersion === 'number' && typeof providedEpoch === 'number') {
    return { version: providedVersion, epoch: providedEpoch };
  }
  const latest = await fetchSingleWorkflowRun(runId, machine);
  return {
    version: latest?.engineVersion ?? providedVersion ?? 1,
    epoch: latest?.engineOwnerEpoch ?? providedEpoch ?? 0
  };
}

async function dispatchWorkflowCommand(args: {
  runId: string;
  machine: string | null;
  expectedVersion?: number;
  epoch?: number;
  command: Record<string, unknown>;
  surface?: 'rail' | 'board';
}): Promise<WorkflowRunRecord | null> {
  const { version, epoch } = await resolveRunVersionAndEpoch(
    args.runId,
    args.machine,
    args.expectedVersion,
    args.epoch
  );
  const res = await sendEngineCommand({
    commandId: crypto.randomUUID(),
    entityId: args.runId,
    expectedVersion: version,
    epoch,
    machine: resolveTargetMachine(args.machine),
    surface: args.surface,
    command: args.command
  });
  if (!res.applied) {
    throw new Error(res.error ?? 'Workflow command was refused by engine.');
  }
  return await fetchSingleWorkflowRun(args.runId, args.machine);
}

export async function pauseWorkflowRun(
  input: PauseWorkflowRunDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command: { kind: 'pause_workflow' }
  });
}

export async function resumeWorkflowRun(
  input: ResumeWorkflowRunDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command: { kind: 'resume_workflow' }
  });
}

export async function cancelWorkflowRun(
  input: CancelWorkflowRunDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command: { kind: 'cancel_run' }
  });
}

export async function retryWorkflowNode(
  input: RetryWorkflowNodeDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command: { kind: 'retry_workflow_step', stepId: input.engineStepId ?? input.nodeId }
  });
}

export async function approveWorkflowGate(
  input: ApproveWorkflowGateDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command: {
      kind: 'decide_workflow_step',
      stepId: input.engineStepId ?? input.nodeId,
      decision: input.approval.approved ? 'approve' : 'deny',
      reply: null
    }
  });
}

export async function answerWorkflowPause(
  input: AnswerWorkflowPauseDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  const command = buildWorkflowStepDecisionCommand({
    stepId: input.engineStepId ?? input.nodeId,
    stepKind: input.stepKind,
    outcomeReason: input.outcomeReason,
    scopeGranted: input.scopeGranted,
    decision: input.decision,
    reply: input.reply
  });
  return await dispatchWorkflowCommand({
    runId: input.runId,
    machine,
    expectedVersion: input.expectedVersion,
    epoch: input.epoch,
    command
  });
}

export async function startWorkflowRun(
  input: StartWorkflowRunDto,
  machine: string | null = null
): Promise<WorkflowRunRecord | null> {
  return await resumeWorkflowRun(input, machine);
}

export async function createWorkflowRun(
  input: CreateWorkflowRunDto,
  machine: string | null = null,
  signal?: AbortSignal
): Promise<WorkflowRunRecord | null> {
  const target = resolveTargetMachine(machine);
  const payload: Record<string, unknown> = {
    workflowPath: input.workflowPath,
    repoRoot: input.repoRoot,
    requestKey: input.idempotencyKey,
    task: input.task,
    inputs: input.input ?? {}
  };
  if (input.projectId) payload.projectId = input.projectId;
  if (input.ownerSessionId) payload.ownerSessionId = input.ownerSessionId;
  if (target) payload.machine = target;

  const page = await socketClient.call<WorkflowRunPageResponse>(
    'workflow',
    'createRun',
    payload,
    { signal }
  );
  if (signal?.aborted) return null;
  const runObj = page.run && typeof page.run === 'object' ? (page.run as Record<string, unknown>) : null;
  if (!runObj) return null;
  const runId = typeof runObj.id === 'string' ? runObj.id : '';
  if (typeof page.next === 'string' && page.next.length > 0 && runId) {
    return await fetchSingleWorkflowRun(runId, machine, signal);
  }
  const steps = Array.isArray(page.steps) ? (page.steps as Record<string, unknown>[]) : [];
  return mapEngineRunAndSteps(runObj, steps);
}

export async function readWorkflowUsage(
  machine: string | null,
  run: WorkflowRunRecord | null,
  allRuns: readonly WorkflowRunRecord[],
  signal?: AbortSignal
): Promise<WorkflowUsageRow[]> {
  const target = resolveTargetMachine(machine);
  const targets = run ? [run] : allRuns;
  const rows: WorkflowUsageRow[] = [];

  await Promise.all(
    targets.map(async (item) => {
      try {
        const totals = await fetchEngineUsage(
          { entityKind: 'run', entityId: item.id, machine: target },
          { signal }
        );
        const inputTokens = totals.inputTokens ?? 0;
        const outputTokens = totals.outputTokens ?? 0;
        const cacheReadTokens = totals.cachedTokens ?? 0;
        const costMicros =
          typeof totals.costNanodollars === 'number' && totals.costNanodollars > 0
            ? Math.round(totals.costNanodollars / 1000)
            : null;
        if (inputTokens > 0 || outputTokens > 0 || costMicros !== null) {
          const stepKey = item.nodes[0]?.nodeId ?? 'run';
          rows.push({
            nodeRunId: `${item.id}:${stepKey}:1`,
            model: 'engine',
            inputTokens,
            outputTokens,
            cacheReadTokens,
            cacheWriteTokens: 0,
            reportedCostMicros: costMicros,
            estimatedCostMicros: null
          });
        }
      } catch {
        // Unmeasured runs stay empty rather than failing the board.
      }
    })
  );
  return rows;
}

export async function readWorkflowReviews(
  machine: string | null,
  run: WorkflowRunRecord,
  signal?: AbortSignal
): Promise<WorkflowReviewReport[]> {
  const target = resolveTargetMachine(machine);
  const reviewNodes = run.nodes.filter((node) => Boolean(node.receiptId));
  const reports: WorkflowReviewReport[] = [];

  await Promise.all(
    reviewNodes.map(async (node) => {
      if (!node.receiptId) return;
      try {
        const raw = await socketClient.call<Record<string, unknown>>(
          'workflow',
          'receipt',
          { receiptId: node.receiptId, limit: 200, ...(target ? { machine: target } : {}) },
          { channel: 'bulk', signal }
        );
        if (signal?.aborted) return;
        reports.push(mapEngineReceiptToReviewReport(run.id, node.nodeId, node.attempt, raw));
      } catch {
        // Ignore missing/unavailable receipts.
      }
    })
  );

  return reports;
}

function decodeBase64Bytes(encoded: string): Uint8Array {
  const binary = atob(encoded);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

export async function readWorkflowProofImage(
  rawPath: string,
  signal: AbortSignal,
  machine: string | null = null
): Promise<Uint8Array> {
  const parsed = parseRemoteWorkspacePath(rawPath);
  const target = resolveTargetMachine(parsed?.machine ?? machine);
  const payload: Record<string, unknown> = {
    path: parsed?.path ?? rawPath
  };
  if (target) payload.machine = target;

  const result = await socketClient.call<{
    mimeType: string;
    dataBase64: string;
    byteLength: number;
  }>('workflow', 'readProofImage', payload, { channel: 'bulk', signal });
  return decodeBase64Bytes(result.dataBase64);
}

export function listWorkflowOwnerInboxSteps(): WorkflowOwnerInboxStep[] {
  return extractOwnerInboxSteps(
    engineStreamStore.topicItems('runs'),
    engineStreamStore.topicItems('needs_me')
  );
}

/**
 * Build Board domain types and pure projections over .NET `board/*` + Engine streams.
 */

import type { EngineItem } from '@/shared/api';
import type { SessionSummary } from '@/entities/session';

export interface BuildBoardNote {
  id: string;
  body: string;
  created_at_ms: number;
}

export type BuildBoardCardState = 'needs_you' | 'running' | 'in_review' | 'done';

export interface BuildBoardCard {
  key: string;
  title: string;
  state: BuildBoardCardState;
  summary: string;
  steps: string[];
  note: string | null;
  task_key: string | null;
  task_url: string | null;
  pr_url: string | null;
  run_id: string | null;
  session_owned_id: string | null;
  written_by: string;
  created_by: string;
  writer_name: string | null;
  created_at_ms: number;
  updated_at_ms: number;
  snoozed_until_ms: number | null;
  run_state: string | null;
  run_step: string | null;
  session_state: string | null;
  notes: BuildBoardNote[];
  stale: number;
}

export interface BuildBoardRun {
  id: string;
  name: string | null;
  task_title: string | null;
  task_key: string | null;
  state: string;
  current_step: string | null;
  steps_done: number;
  steps_total: number;
  round: number | null;
  findings: number | null;
  notes: BuildBoardNote[];
}

export interface BuildBoardStep {
  run_id: string;
  node_id: string;
  engine_step_id: string;
  engine_run_version: number;
  engine_owner_epoch: number;
  need_id: string | null;
  need_version: number | null;
  step_kind: string;
  state: 'waiting-input' | 'waiting-approval';
  reason: string | null;
  owned_id: string | null;
  code: string | null;
  scope_granted: boolean;
  attempt: number;
  workflow_name: string | null;
  task_key: string | null;
  updated_at_ms: number;
  notes: BuildBoardNote[];
}

export interface BuildBoardQuestion {
  id: number;
  key: string;
  source: 'board' | 'engine_need';
  task_key: string;
  question_key: string;
  generation: number;
  question_kind: 'text' | 'approval' | 'choice' | 'permission' | 'form';
  need_id: string | null;
  need_version: number;
  session_epoch: number | null;
  title: string;
  body: string;
  recommended: string | null;
  session_owned_id: string;
  session_name: string | null;
  session_state: string | null;
  answer: string | null;
  asked_at_ms: number;
  answered_at_ms: number | null;
}

export interface BuildBoardMachineSnapshot {
  machine: string;
  value: {
    cards: BuildBoardCard[];
    runs: BuildBoardRun[];
    steps: BuildBoardStep[];
    counts: Partial<Record<BuildBoardCardState, number>>;
    session_notes: Array<{ target: string; notes: BuildBoardNote[] }>;
    questions: BuildBoardQuestion[];
  };
}

export type BuildBoardCardAction = 'done' | 'edit' | 'snooze' | 'drop' | 'undo' | 'clear_done';
export type BuildBoardStepDecision = 'approve' | 'deny' | 'retry' | 'continue' | 'stop';

export interface BuildBoardCardEditPatch {
  title?: string | null;
  summary?: string | null;
  state?: string | null;
}

export interface BuildBoardOwnerCardOverrideDto {
  machineId: string;
  taskKey: string;
  snoozedUntilMs?: number | null;
  droppedAtMs?: number | null;
}

export interface BuildBoardOwnerNoteDto {
  id: string;
  machineId: string;
  target: string;
  body: string;
  createdAtMs: number;
}

export interface BuildBoardOwnerStateDto {
  cardOverrides?: BuildBoardOwnerCardOverrideDto[];
  notes?: BuildBoardOwnerNoteDto[];
}

export interface BuildBoardStepAction {
  decision: BuildBoardStepDecision;
  label: string;
  primary?: boolean;
}

export interface BuildBoardNotification {
  title: string;
  body: string;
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

function stableNumericId(seed: string, fallbackIndex: number): number {
  const digits = /(\d+)/.exec(seed);
  if (digits) return Number(digits[1]);
  let hash = 0;
  for (let i = 0; i < seed.length; i += 1) {
    hash = (hash * 31 + seed.charCodeAt(i)) | 0;
  }
  return Math.abs(hash) % 1000 || fallbackIndex + 1;
}

export function mapBoardTaskState(rawState: string, attentionGroup: number, prUrl: string | null): BuildBoardCardState {
  if (attentionGroup === 0 || rawState === 'waiting') return 'needs_you';
  if (rawState === 'completed' || rawState === 'failed' || rawState === 'cancelled') return 'done';
  if (prUrl && (rawState === 'running' || rawState === 'paused')) return 'in_review';
  return 'running';
}

export function sessionWaitsOnOwner(
  session: SessionSummary,
  openNeedSessionIds: ReadonlySet<string>
): boolean {
  if (openNeedSessionIds.has(session.id)) return true;
  const st = (session.status ?? '').toLowerCase();
  return st === 'waiting-approval' || st === 'waiting-input' || st === 'needs_me' || st === 'waiting';
}

export function sessionWaitingLabel(session: SessionSummary): string {
  const st = (session.status ?? '').toLowerCase();
  if (st === 'waiting-approval') return 'Waiting for approval';
  return 'Waiting for your answer';
}

const RETRYABLE_WAITING_REASONS = new Set(['session_lost', 'timed_out', 'interrupted', 'command_uncertain']);

export function supportedBuildBoardStepActions(
  step: Pick<BuildBoardStep, 'step_kind' | 'code' | 'scope_granted'>
): BuildBoardStepAction[] {
  if (step.step_kind === 'gate') {
    return [{ decision: 'approve', label: 'Approve', primary: true }];
  }
  if (step.step_kind === 'command' && step.code === 'policy') {
    return [
      { decision: 'approve', label: 'Allow once', primary: true },
      { decision: 'deny', label: 'Deny' },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  if (step.code && RETRYABLE_WAITING_REASONS.has(step.code)) {
    return [
      { decision: 'retry', label: 'Retry', primary: true },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  if (step.code === 'scope_required' && step.scope_granted) {
    return [
      { decision: 'continue', label: 'Continue', primary: true },
      { decision: 'stop', label: 'Stop' }
    ];
  }
  return [{ decision: 'stop', label: 'Stop' }];
}

export function buildBuildBoardStepCommand(
  step: Pick<BuildBoardStep, 'engine_step_id' | 'step_kind' | 'code' | 'scope_granted'>,
  decision: BuildBoardStepDecision
): Record<string, unknown> {
  if (decision === 'stop') {
    return { kind: 'cancel_run' };
  }
  const canApproveOrDeny =
    step.step_kind === 'gate' || (step.step_kind === 'command' && step.code === 'policy');
  if (decision === 'approve' || decision === 'deny') {
    if (!canApproveOrDeny) {
      throw new Error(`Decision "${decision}" is not supported for waiting step (${step.step_kind}/${step.code ?? 'unknown'}).`);
    }
    return { kind: 'decide_workflow_step', stepId: step.engine_step_id, decision, reply: null };
  }
  if (decision === 'retry') {
    if (!step.code || !RETRYABLE_WAITING_REASONS.has(step.code)) {
      throw new Error(`Decision "retry" is not supported for waiting step (${step.step_kind}/${step.code ?? 'unknown'}).`);
    }
    return { kind: 'decide_workflow_step', stepId: step.engine_step_id, decision: 'retry', reply: null };
  }
  if (decision === 'continue') {
    if (step.code !== 'scope_required' || !step.scope_granted) {
      throw new Error(`Decision "continue" is not supported for waiting step (${step.step_kind}/${step.code ?? 'unknown'}).`);
    }
    return { kind: 'decide_workflow_step', stepId: step.engine_step_id, decision: 'continue', reply: null };
  }
  throw new Error(`Unsupported workflow step decision: ${String(decision)}`);
}

function findSessionEpoch(
  sessionItems: readonly EngineItem[],
  machine: string,
  sessionId: string
): number | null {
  if (!sessionId) return null;
  let fallback: number | null = null;
  for (const item of sessionItems) {
    if (item.key.kind !== 'session' || item.key.id !== sessionId) continue;
    const epoch = item.value.epoch;
    if (typeof epoch !== 'number' || !Number.isFinite(epoch)) continue;
    if (item.key.machine === machine) return epoch;
    if (fallback === null) fallback = epoch;
  }
  return fallback;
}

export async function resolveBuildBoardQuestionEpoch(
  machine: string,
  question: Pick<BuildBoardQuestion, 'session_epoch' | 'session_owned_id'>,
  deps: {
    sessionItems: readonly EngineItem[];
    readSessionEntity?: (sessionId: string) => Promise<Record<string, unknown> | null>;
  }
): Promise<number> {
  if (typeof question.session_epoch === 'number' && Number.isFinite(question.session_epoch)) {
    return question.session_epoch;
  }
  const fromStream = findSessionEpoch(deps.sessionItems, machine, question.session_owned_id);
  if (fromStream !== null) return fromStream;
  if (question.session_owned_id && deps.readSessionEntity) {
    try {
      const entity = await deps.readSessionEntity(question.session_owned_id);
      if (entity && typeof entity.epoch === 'number' && Number.isFinite(entity.epoch)) {
        return entity.epoch;
      }
    } catch {
      // Fall back to 0 only when session entity lookup is unavailable.
    }
  }
  return 0;
}

/**
 * Merges .NET `board/page` (+ fetched `board/task` details) with live Engine `runs`, `needs_me`,
 * and `sessions` streams into the multi-machine board snapshots rendered by BoardCards & BoardLive.
 */
export function assembleBuildBoardSnapshots(params: {
  boardPage: Record<string, unknown> | null;
  taskDetails: ReadonlyMap<string, Record<string, unknown>>;
  runItems: readonly EngineItem[];
  needItems: readonly EngineItem[];
  sessionItems?: readonly EngineItem[];
  sessions: readonly SessionSummary[];
  localMachine: string;
  todayMidnightMs: number;
  ownerState?: BuildBoardOwnerStateDto | null;
}): BuildBoardMachineSnapshot[] {
  const {
    boardPage,
    taskDetails,
    runItems,
    needItems,
    sessionItems = [],
    sessions,
    localMachine,
    todayMidnightMs,
    ownerState = null
  } = params;
  const byMachine = new Map<string, BuildBoardMachineSnapshot>();
  const normalizeMachine = (machineId: string): string => (machineId === 'local' ? localMachine : machineId);

  const ensureMachine = (machineId: string): BuildBoardMachineSnapshot => {
    const key = normalizeMachine(machineId);
    let existing = byMachine.get(key);
    if (!existing) {
      existing = {
        machine: key,
        value: {
          cards: [],
          runs: [],
          steps: [],
          counts: { needs_you: 0, running: 0, in_review: 0, done: 0 },
          session_notes: [],
          questions: []
        }
      };
      byMachine.set(key, existing);
    }
    return existing;
  };

  const overridesByCard = new Map<string, BuildBoardOwnerCardOverrideDto>();
  for (const ov of ownerState?.cardOverrides ?? []) {
    overridesByCard.set(`${normalizeMachine(ov.machineId)}::${ov.taskKey}`, ov);
  }
  const notesByTarget = new Map<string, BuildBoardNote[]>();
  const sessionNoteTargets = new Map<string, Map<string, BuildBoardNote[]>>();
  for (const raw of ownerState?.notes ?? []) {
    const m = normalizeMachine(raw.machineId);
    const note: BuildBoardNote = { id: raw.id, body: raw.body, created_at_ms: raw.createdAtMs };
    const key = `${m}::${raw.target}`;
    const list = notesByTarget.get(key);
    if (list) list.push(note);
    else notesByTarget.set(key, [note]);
    if (raw.target.startsWith('session:')) {
      let byTarget = sessionNoteTargets.get(m);
      if (!byTarget) { byTarget = new Map(); sessionNoteTargets.set(m, byTarget); }
      const sList = byTarget.get(raw.target);
      if (sList) sList.push(note);
      else byTarget.set(raw.target, [note]);
    }
  }

  const sessionById = new Map(sessions.map((s) => [s.id, s]));
  ensureMachine(localMachine);
  for (const [m, targets] of sessionNoteTargets.entries()) {
    const snap = ensureMachine(m);
    for (const [target, notes] of targets.entries()) snap.value.session_notes.push({ target, notes });
  }

  // 1. Project .NET `board/page` items + `board/task` questions/steps
  const rawItems = Array.isArray(boardPage?.items) ? (boardPage.items as Record<string, unknown>[]) : [];
  for (const summary of rawItems) {
    const task = (summary.task && typeof summary.task === 'object' ? summary.task : {}) as Record<string, unknown>;
    const machineId = str(task.machineId, 'local');
    const taskKey = str(task.taskKey);
    if (!taskKey) continue;
    const snap = ensureMachine(machineId);
    const override = overridesByCard.get(`${snap.machine}::${taskKey}`);
    if (override?.droppedAtMs != null) continue;
    const attentionGroup = num(summary.attentionGroup, 1);
    const prUrl = nullableStr(task.prUrl);
    const state = mapBoardTaskState(str(task.state, 'running'), attentionGroup, prUrl);
    const detail = taskDetails.get(`${machineId}::${taskKey}`);
    const detailSteps = Array.isArray(detail?.steps) ? (detail.steps as Record<string, unknown>[]) : [];
    const detailQuestions = Array.isArray(detail?.questions) ? (detail.questions as Record<string, unknown>[]) : [];
    const creatorId = nullableStr(task.creatorSessionId);
    const creatorSession = creatorId ? sessionById.get(creatorId) : undefined;

    const card: BuildBoardCard = {
      key: taskKey,
      title: str(task.title, taskKey),
      state,
      summary: str(task.summary),
      steps: detailSteps.map((st) => str(st.text)).filter(Boolean),
      note: null,
      task_key: taskKey,
      task_url: nullableStr(task.taskUrl),
      pr_url: prUrl,
      run_id: null,
      session_owned_id: creatorId,
      written_by: creatorId ?? 'agent',
      created_by: creatorId ?? 'agent',
      writer_name: creatorSession?.title ?? null,
      created_at_ms: num(task.startedAt, Date.now()),
      updated_at_ms: num(task.updatedAt, Date.now()),
      snoozed_until_ms: override?.snoozedUntilMs ?? null,
      run_state: null,
      run_step: null,
      session_state: creatorSession?.status ?? null,
      notes: notesByTarget.get(`${snap.machine}::card:${taskKey}`) ?? [],
      stale: 0
    };
    snap.value.cards.push(card);
    snap.value.counts[state] = (snap.value.counts[state] ?? 0) + 1;

    detailQuestions.forEach((rawQ, idx) => {
      const answeredAt = typeof rawQ.answeredAt === 'number' ? rawQ.answeredAt : null;
      if (answeredAt !== null && answeredAt < todayMidnightMs) return;
      const ansObj = rawQ.answer && typeof rawQ.answer === 'object' ? (rawQ.answer as Record<string, unknown>) : null;
      const answerText = ansObj
        ? str(ansObj.text, str(ansObj.kind))
        : null;
      const qKey = str(rawQ.questionKey, `q-${idx + 1}`);
      snap.value.questions.push({
        id: stableNumericId(qKey, idx),
        key: `${taskKey}:${qKey}`,
        source: 'board',
        task_key: taskKey,
        question_key: qKey,
        generation: num(rawQ.generation, 1),
        question_kind: str(rawQ.kind) === 'approval' ? 'approval' : 'text',
        need_id: null,
        need_version: 0,
        session_epoch: null,
        title: str(task.title, taskKey),
        body: str(rawQ.prompt),
        recommended: nullableStr(rawQ.recommendation),
        session_owned_id: creatorId ?? '',
        session_name: creatorSession?.title ?? taskKey,
        session_state: creatorSession?.status ?? null,
        answer: answerText,
        asked_at_ms: num(rawQ.askedAt, num(task.updatedAt, Date.now())),
        answered_at_ms: answeredAt
      });
    });
  }

  // 2. Project live Engine `runs` + `step` items for BoardLive ("Workflow runs" + "Messages for you")
  const runMap = new Map<string, EngineItem>();
  const stepsByRun = new Map<string, EngineItem[]>();
  for (const item of runItems) {
    if (item.key.kind === 'run') {
      runMap.set(`${item.key.machine}::${item.key.id}`, item);
    } else if (item.key.kind === 'step') {
      const runId = str(item.value.runId);
      if (!runId) continue;
      const k = `${item.key.machine}::${runId}`;
      const list = stepsByRun.get(k);
      if (list) list.push(item);
      else stepsByRun.set(k, [item]);
    }
  }

  const openNeedsByStep = new Map<string, EngineItem>();
  for (const need of needItems) {
    if (str(need.value.state) !== 'open') continue;
    const stepId = nullableStr(need.value.stepId);
    const runId = nullableStr(need.value.runId);
    if (stepId && runId) {
      openNeedsByStep.set(`${need.key.machine}::${runId}::${stepId}`, need);
      continue;
    }
    // Non-step Engine `needs_me` shows in BoardQuestions when addressed to owner
    if (need.value.forOwner === false) continue;
    const snap = ensureMachine(need.key.machine);
    const sessionId = str(need.value.sessionId);
    const session = sessionById.get(sessionId);
    const displayNum = num(need.value.displayNumber, stableNumericId(need.key.id, snap.value.questions.length));
    const answeredAt = typeof need.value.answeredMs === 'number' ? need.value.answeredMs : null;
    snap.value.questions.push({
      id: displayNum,
      key: `need:${need.key.id}`,
      source: 'engine_need',
      task_key: need.key.id,
      question_key: need.key.id,
      generation: need.version,
      question_kind:
        str(need.value.inputMode) === 'permission'
          ? 'permission'
          : str(need.value.inputMode) === 'choice'
            ? 'choice'
            : str(need.value.inputMode) === 'form'
              ? 'form'
              : 'text',
      need_id: need.key.id,
      need_version: need.version,
      session_epoch: findSessionEpoch(sessionItems, need.key.machine, sessionId),
      title: str(need.value.title, str(need.value.text, 'Agent needs your answer')),
      body: str(need.value.text),
      recommended: nullableStr(need.value.recommendation),
      session_owned_id: sessionId,
      session_name: session?.title ?? 'Session',
      session_state: session?.status ?? null,
      answer: nullableStr(need.value.answerText),
      asked_at_ms: num(need.value.createdMs, Date.now()),
      answered_at_ms: answeredAt
    });
  }

  for (const [key, runItem] of runMap.entries()) {
    const v = runItem.value;
    const state = str(v.state, 'running');
    const isTerminal = state === 'succeeded' || state === 'completed' || state === 'failed' || state === 'cancelled';
    const steps = stepsByRun.get(key) ?? [];
    const snap = ensureMachine(runItem.key.machine);
    const runTitle = str(v.title, runItem.key.id);
    const ownerEpoch = num(v.ownerEpoch, 0);

    if (!isTerminal) {
      const doneCount = steps.filter((s) => {
        const st = str(s.value.state);
        return st === 'succeeded' || st === 'completed' || st === 'skipped';
      }).length;
      const activeStep = steps.find((s) => {
        const st = str(s.value.state);
        return st === 'running' || st === 'waiting';
      });
      snap.value.runs.push({
        id: runItem.key.id,
        name: runTitle,
        task_title: runTitle,
        task_key: nullableStr(v.definitionPath)?.split('/').at(-1) ?? null,
        state: state === 'needs_me' ? 'waiting-approval' : state,
        current_step: activeStep ? str(activeStep.value.definitionKey, str(activeStep.value.name)) : null,
        steps_done: doneCount,
        steps_total: steps.length,
        round: activeStep && typeof activeStep.value.round === 'number' ? activeStep.value.round : null,
        findings: null,
        notes: notesByTarget.get(`${snap.machine}::run:${runItem.key.id}`) ?? []
      });
    }

    for (const stepItem of steps) {
      const sv = stepItem.value;
      const stepState = str(sv.state);
      const needsOwner = sv.needsOwner === true || stepState === 'waiting';
      if (!needsOwner || isTerminal) continue;
      const linkedNeed = openNeedsByStep.get(`${runItem.key.machine}::${runItem.key.id}::${stepItem.key.id}`);
      const kind = str(sv.kind, 'gate');
      const nodeId = str(sv.definitionKey, str(sv.name, stepItem.key.id));
      snap.value.steps.push({
        run_id: runItem.key.id,
        node_id: nodeId,
        engine_step_id: stepItem.key.id,
        engine_run_version: runItem.version,
        engine_owner_epoch: ownerEpoch,
        need_id: linkedNeed?.key.id ?? null,
        need_version: linkedNeed?.version ?? null,
        step_kind: kind,
        state: kind === 'gate' ? 'waiting-approval' : 'waiting-input',
        reason:
          nullableStr(linkedNeed?.value.text) ??
          nullableStr(sv.explanation) ??
          nullableStr(sv.outcomeReason) ??
          nullableStr(sv.detail),
        owned_id: nullableStr(sv.sessionId) ?? nullableStr(v.ownerSessionId),
        code: nullableStr(sv.outcomeReason),
        scope_granted: sv.scopeGranted === true,
        attempt: num(sv.attempt, 1),
        workflow_name: runTitle,
        task_key: null,
        updated_at_ms: num(sv.updatedMs, num(v.updatedMs, Date.now())),
        notes: notesByTarget.get(`${snap.machine}::step:${runItem.key.id}/${nodeId}`) ?? []
      });
    }
  }

  return [...byMachine.values()];
}

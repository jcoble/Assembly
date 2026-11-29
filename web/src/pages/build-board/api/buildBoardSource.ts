/**
 * Live .NET WebSocket source for the Build Board (`board/*` + Engine `runs`/`needs_me` + `engine/command`).
 */

import {
  answerBoardQuestion,
  backendGap,
  engineStreamStore,
  sendEngineCommand,
  socketClient,
  socketConnectionStore,
  subscribeBoard
} from '@/shared/api';
import { sessionDirectoryStore } from '@/entities/session';
import {
  assembleBuildBoardSnapshots,
  buildBuildBoardStepCommand,
  resolveBuildBoardQuestionEpoch,
  type BuildBoardCardAction,
  type BuildBoardMachineSnapshot,
  type BuildBoardQuestion,
  type BuildBoardStep,
  type BuildBoardStepDecision
} from '../model/buildBoardRecords';

export function subscribeBuildBoardChanges(onChange: () => void): () => void {
  return subscribeBoard((event) => {
    if (event.type === 'change' || event.type === 'state') {
      onChange();
    }
  });
}

export async function fetchBuildBoardPage(
  signal: AbortSignal,
  key = 'build-board:page'
): Promise<Record<string, unknown>> {
  return await socketClient.call<Record<string, unknown>>(
    'board',
    'page',
    { project: null, state: null, cursor: null },
    { signal, key }
  );
}

export async function readBuildBoard(
  todayMidnightMs: number,
  signal: AbortSignal
): Promise<BuildBoardMachineSnapshot[]> {
  const localMachine = socketConnectionStore.localEngineMachine ?? 'local';
  const boardPage = await fetchBuildBoardPage(signal, 'build-board:page');
  if (signal.aborted) return [];

  const rawItems = Array.isArray(boardPage.items) ? (boardPage.items as Record<string, unknown>[]) : [];
  // Fetch full task details (questions & steps) for tasks with unanswered questions or top active tasks.
  const detailTargets = rawItems
    .filter((item, index) => {
      const qCount = typeof item.questionCount === 'number' ? item.questionCount : 0;
      return qCount > 0 || index < 12;
    })
    .map((item) => {
      const task = (item.task && typeof item.task === 'object' ? item.task : {}) as Record<string, unknown>;
      return {
        machineId: typeof task.machineId === 'string' ? task.machineId : 'local',
        taskKey: typeof task.taskKey === 'string' ? task.taskKey : ''
      };
    })
    .filter((t) => t.taskKey.length > 0);

  const taskDetails = new Map<string, Record<string, unknown>>();
  if (detailTargets.length > 0) {
    const fetched = await Promise.all(
      detailTargets.map(async (target) => {
        try {
          const detail = await socketClient.call<Record<string, unknown>>(
            'board',
            'task',
            {
              machineId: target.machineId,
              taskKey: target.taskKey,
              beforeSeq: null,
              questionCursor: null
            },
            { signal, key: `build-board:task:${target.machineId}:${target.taskKey}` }
          );
          return { key: `${target.machineId}::${target.taskKey}`, detail };
        } catch {
          return null;
        }
      })
    );
    if (signal.aborted) return [];
    for (const entry of fetched) {
      if (entry) taskDetails.set(entry.key, entry.detail);
    }
  }

  return assembleBuildBoardSnapshots({
    boardPage,
    taskDetails,
    runItems: engineStreamStore.topicItems('runs'),
    needItems: engineStreamStore.topicItems('needs_me'),
    sessionItems: engineStreamStore.topicItems('sessions'),
    sessions: sessionDirectoryStore.list,
    localMachine,
    todayMidnightMs
  });
}

export async function submitBuildBoardQuestionAnswer(
  machine: string,
  question: BuildBoardQuestion,
  answerText: string,
  options: { signal?: AbortSignal; dismiss?: boolean } = {}
): Promise<void> {
  const localMachine = socketConnectionStore.localEngineMachine ?? 'local';
  const targetMachine = machine === localMachine ? 'local' : machine;
  const remoteMachine = machine === localMachine || machine === 'local' ? undefined : machine;

  if (question.source === 'board') {
    const answerValue =
      question.question_kind === 'approval'
        ? { kind: options.dismiss || answerText.toLowerCase() === 'no' ? 'deny' : 'approve', text: null }
        : { kind: 'text', text: answerText.slice(0, 600) };
    await answerBoardQuestion(
      {
        machineId: targetMachine,
        taskKey: question.task_key,
        questionKey: question.question_key,
        generation: question.generation,
        answerKey: crypto.randomUUID(),
        answer: answerValue
      },
      { signal: options.signal }
    );
    return;
  }

  if (!question.need_id) {
    throw new Error('Question has no backing need identifier.');
  }
  const sessionEpoch = await resolveBuildBoardQuestionEpoch(machine, question, {
    sessionItems: engineStreamStore.topicItems('sessions'),
    readSessionEntity: async (sessionId) => {
      const entity = await socketClient.call<Record<string, unknown> | null>(
        'engine',
        'entity',
        { entityKind: 'session', entityId: sessionId, machine: remoteMachine },
        { channel: 'bulk', signal: options.signal }
      );
      return entity && typeof entity === 'object' ? entity : null;
    }
  });
  const result = await sendEngineCommand(
    {
      commandId: crypto.randomUUID(),
      entityId: question.need_id,
      expectedVersion: question.need_version,
      epoch: sessionEpoch,
      machine: remoteMachine,
      surface: 'board',
      command: {
        kind: 'resolve_need',
        state: options.dismiss ? 'dismissed' : 'answered',
        answer: options.dismiss ? null : answerText,
        reason: options.dismiss ? 'dismissed' : null
      }
    },
    { signal: options.signal }
  );
  if (!result.applied) {
    throw new Error(result.error ?? 'Could not record the answer.');
  }
}

export async function submitBuildBoardStepDecision(
  machine: string,
  step: BuildBoardStep,
  decision: BuildBoardStepDecision
): Promise<void> {
  const localMachine = socketConnectionStore.localEngineMachine ?? 'local';
  const command = buildBuildBoardStepCommand(step, decision);

  const result = await sendEngineCommand({
    commandId: crypto.randomUUID(),
    entityId: step.run_id,
    expectedVersion: step.engine_run_version,
    epoch: step.engine_owner_epoch,
    machine: machine === localMachine || machine === 'local' ? undefined : machine,
    surface: 'board',
    command
  });
  if (!result.applied) {
    throw new Error(result.error ?? 'Workflow decision was not applied.');
  }
}

export async function checkBuildBoardNotionConnected(signal: AbortSignal): Promise<boolean> {
  try {
    const res = await socketClient.call<Record<string, unknown>>('notion', 'settings', {}, { signal });
    if (signal.aborted) return false;
    return Boolean(res?.dataSourceId && (res?.hasToken || res?.connected));
  } catch {
    return false;
  }
}

export async function changeBuildBoardCard(
  _machine: string,
  _key: string,
  _action: BuildBoardCardAction,
  _at: number,
  _signal: AbortSignal
): Promise<boolean> {
  backendGap('board', 'changeCard', 'mac-command-bar:board/boardSource.ts:changeBoardCard');
}

export async function addBuildBoardNote(
  _machine: string,
  _target: string,
  _body: string,
  _nowMs: number,
  _signal: AbortSignal
): Promise<boolean> {
  backendGap('board', 'addNote', 'mac-command-bar:board/boardSource.ts:addBoardNote');
}

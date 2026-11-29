import assert from 'node:assert/strict';
import test from 'node:test';
import type { EngineItem } from '@/shared/api';
import {
  assembleBuildBoardSnapshots,
  buildBuildBoardStepCommand,
  resolveBuildBoardQuestionEpoch,
  supportedBuildBoardStepActions,
  type BuildBoardQuestion,
  type BuildBoardStep
} from './buildBoardRecords.ts';

test('assembleBuildBoardSnapshots carries owning session epoch onto Engine questions and resolves nonzero epoch via stream or entity fallback', async () => {
  const sessionItems: EngineItem[] = [
    {
      key: { machine: 'local-engine', kind: 'session', id: 'sess-resumed' },
      version: 4,
      value: { id: 'sess-resumed', epoch: 5, state: 'idle' }
    }
  ];
  const needItems: EngineItem[] = [
    {
      key: { machine: 'local-engine', kind: 'needs_me', id: 'need-1' },
      version: 2,
      value: {
        state: 'open',
        forOwner: true,
        sessionId: 'sess-resumed',
        title: 'Choose rollout window',
        text: 'Roll out now or tonight?',
        createdMs: 10_000
      }
    }
  ];

  const snapshots = assembleBuildBoardSnapshots({
    boardPage: { items: [], counts: { total: 0, running: 0, needsYou: 0, terminal: 0 } },
    taskDetails: new Map(),
    runItems: [],
    needItems,
    sessionItems,
    sessions: [],
    localMachine: 'local-engine',
    todayMidnightMs: 0
  });

  assert.equal(snapshots.length, 1);
  assert.equal(snapshots[0].value.questions.length, 1);
  const q = snapshots[0].value.questions[0];
  assert.equal(q.session_epoch, 5);

  // Uses projected nonzero epoch without calling entity lookup.
  let entityLookups = 0;
  const fromProjection = await resolveBuildBoardQuestionEpoch('local-engine', q, {
    sessionItems: [],
    readSessionEntity: async () => {
      entityLookups += 1;
      return { epoch: 99 };
    }
  });
  assert.equal(fromProjection, 5);
  assert.equal(entityLookups, 0);

  // When projection had null epoch, resolves from live session stream first.
  const withoutEpoch: BuildBoardQuestion = { ...q, session_epoch: null };
  const fromStream = await resolveBuildBoardQuestionEpoch('local-engine', withoutEpoch, {
    sessionItems,
    readSessionEntity: async () => {
      entityLookups += 1;
      return { epoch: 99 };
    }
  });
  assert.equal(fromStream, 5);
  assert.equal(entityLookups, 0);

  // When sessions stream is not hydrated for the owning session, falls back to engine/entity lookup.
  const fromEntity = await resolveBuildBoardQuestionEpoch('local-engine', withoutEpoch, {
    sessionItems: [],
    readSessionEntity: async (sessionId) => {
      entityLookups += 1;
      assert.equal(sessionId, 'sess-resumed');
      return { id: sessionId, epoch: 7 };
    }
  });
  assert.equal(fromEntity, 7);
  assert.equal(entityLookups, 1);
});

test('Build Board waiting-step actions and commands match WorkflowControlTransitions.StepControl', () => {
  const baseStep: BuildBoardStep = {
    run_id: 'run-1',
    node_id: 'build',
    engine_step_id: 'step-1',
    engine_run_version: 3,
    engine_owner_epoch: 2,
    need_id: null,
    need_version: null,
    step_kind: 'agent',
    state: 'waiting-input',
    reason: 'Session was lost mid-turn',
    owned_id: 'sess-1',
    code: 'session_lost',
    scope_granted: false,
    attempt: 1,
    workflow_name: 'Ship feature',
    task_key: null,
    updated_at_ms: 1000,
    notes: []
  };

  // Agent recovery waits (`session_lost`, `timed_out`, `interrupted`, `command_uncertain`) expose Retry + Stop ONLY (no Approve/Accept).
  for (const code of ['session_lost', 'timed_out', 'interrupted', 'command_uncertain']) {
    const step: BuildBoardStep = { ...baseStep, code };
    const actions = supportedBuildBoardStepActions(step);
    assert.deepEqual(
      actions.map((a) => a.decision),
      ['retry', 'stop'],
      `expected retry+stop for ${code}`
    );
    assert.deepEqual(buildBuildBoardStepCommand(step, 'retry'), {
      kind: 'decide_workflow_step',
      stepId: 'step-1',
      decision: 'retry',
      reply: null
    });
    assert.deepEqual(buildBuildBoardStepCommand(step, 'stop'), { kind: 'cancel_run' });
    assert.throws(() => buildBuildBoardStepCommand(step, 'approve'), /not supported/i);
  }

  // Gate step allows approve/deny/stop.
  const gateStep: BuildBoardStep = { ...baseStep, step_kind: 'gate', state: 'waiting-approval', code: 'owner_gate' };
  assert.deepEqual(
    supportedBuildBoardStepActions(gateStep).map((a) => a.decision),
    ['approve']
  );
  assert.deepEqual(buildBuildBoardStepCommand(gateStep, 'approve'), {
    kind: 'decide_workflow_step',
    stepId: 'step-1',
    decision: 'approve',
    reply: null
  });

  // Command policy authorization allows approve (allow_once), deny, stop — NOT retry.
  const policyStep: BuildBoardStep = { ...baseStep, step_kind: 'command', code: 'policy' };
  assert.deepEqual(
    supportedBuildBoardStepActions(policyStep).map((a) => a.decision),
    ['approve', 'deny', 'stop']
  );
  assert.deepEqual(buildBuildBoardStepCommand(policyStep, 'approve'), {
    kind: 'decide_workflow_step',
    stepId: 'step-1',
    decision: 'approve',
    reply: null
  });
  assert.throws(() => buildBuildBoardStepCommand(policyStep, 'retry'), /not supported/i);

  // Scope-required wait with scope granted allows continue + stop; without grant allows only stop.
  const grantedScopeStep: BuildBoardStep = { ...baseStep, code: 'scope_required', scope_granted: true };
  assert.deepEqual(
    supportedBuildBoardStepActions(grantedScopeStep).map((a) => a.decision),
    ['continue', 'stop']
  );
  assert.deepEqual(buildBuildBoardStepCommand(grantedScopeStep, 'continue'), {
    kind: 'decide_workflow_step',
    stepId: 'step-1',
    decision: 'continue',
    reply: null
  });
  const ungrantedScopeStep: BuildBoardStep = { ...baseStep, code: 'scope_required', scope_granted: false };
  assert.deepEqual(
    supportedBuildBoardStepActions(ungrantedScopeStep).map((a) => a.decision),
    ['stop']
  );
});

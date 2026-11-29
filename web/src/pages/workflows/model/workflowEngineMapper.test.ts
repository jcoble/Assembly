import assert from 'node:assert/strict';
import test from 'node:test';
import type { EngineItem } from '@/shared/api';
import {
  buildWorkflowStepDecisionCommand,
  collectWorkflowRunPages,
  extractOwnerInboxSteps,
  mapEngineHistoryItems,
  mapEngineReceiptToReviewReport,
  mapEngineRunAndSteps,
  supportedWorkflowWaitingActions
} from './workflowEngineMapper.ts';
import { buildWorkflowTimeline } from './workflowTimelineProjection.ts';

test('workflowEngineMapper maps .NET runs, steps, owner inbox, receipts, and timeline ordering accurately', () => {
  const rawRun = {
    id: 'run-1',
    version: 7,
    machine: 'local-engine',
    ownerEpoch: 3,
    ownerSessionId: 'sess-owner',
    title: 'Ship per-tenant rate limits',
    definitionPath: '.assembly/workflows/ship-feature.yml',
    definitionHash: 'hash-1',
    state: 'needs_me',
    stage: 'approve',
    paused: false,
    createdMs: 1000,
    updatedMs: 5000,
    branch: 'feature/rate-limit',
    worktree: '/repo/wt'
  };

  const rawSteps = [
    {
      id: 'step-1',
      definitionKey: 'build',
      name: 'Build',
      labelPresent: 'Building',
      labelPast: 'Built',
      kind: 'agent',
      result: 'build',
      state: 'succeeded',
      attempt: 1,
      maxAttempts: 3,
      startedMs: 1100,
      endedMs: 2000,
      sessionId: 'sess-build',
      dependencies: []
    },
    {
      id: 'step-2',
      definitionKey: 'review',
      name: 'Review',
      labelPresent: 'Reviewing',
      labelPast: 'Reviewed',
      kind: 'review',
      result: 'review',
      state: 'succeeded',
      attempt: 2,
      maxAttempts: 3,
      startedMs: 2100,
      endedMs: 3000,
      receiptId: 'rcpt-review-1',
      dependencies: [{ id: 'step-1', optional: false }]
    },
    {
      id: 'step-3',
      definitionKey: 'approve',
      name: 'Approve',
      labelPresent: 'Waiting for approval',
      labelPast: 'Approved',
      kind: 'gate',
      state: 'waiting',
      attempt: 1,
      maxAttempts: 1,
      startedMs: 3100,
      needsOwner: true,
      detail: 'Merge once diff looks good?',
      dependencies: [{ id: 'step-2', optional: false }]
    }
  ];

  const mapped = mapEngineRunAndSteps(rawRun, rawSteps);
  assert.equal(mapped.state, 'waiting-approval');
  assert.equal(mapped.engineVersion, 7);
  assert.equal(mapped.engineOwnerEpoch, 3);
  assert.deepEqual(
    mapped.definition.nodes.map((n) => ({ id: n.id, deps: n.dependsOn })),
    [
      { id: 'build', deps: [] },
      { id: 'review', deps: ['build'] },
      { id: 'approve', deps: ['review'] }
    ]
  );
  assert.equal(mapped.nodes[2].engineStepId, 'step-3');
  assert.equal(mapped.nodes[2].state, 'waiting-approval');

  const history = mapEngineHistoryItems(
    [
      {
        historySeq: 1,
        atMs: 4000,
        stepId: 'step-3',
        attempt: 1,
        kind: 'workflow_decision',
        body: { decision: 'approve', reply: null }
      }
    ],
    new Map([['step-3', 'approve']])
  );
  const timeline = buildWorkflowTimeline(history, [], mapped);
  assert.equal(timeline.length, 1);
  assert.equal(timeline[0].nodeId, 'approve');
  assert.equal(timeline[0].kind, 'owner');

  const report = mapEngineReceiptToReviewReport('run-1', 'review', 2, {
    receipt: { updatedMs: 2900 },
    sections: [
      { section: 'verdict', type: 'string', value: 'fail' },
      { section: 'findings', type: 'string', value: '[P1] src/limiter.ts:4 — off by one' }
    ]
  });
  assert.equal(report.attemptId, 'run-1:review:2');
  assert.deepEqual(report.report, {
    verdict: 'fail',
    findings: ['[P1] src/limiter.ts:4 — off by one']
  });

  // Owner inbox extracts waiting steps from active runs and ignores terminal runs.
  const runItems: EngineItem[] = [
    {
      key: { machine: 'local-engine', kind: 'run', id: 'run-1' },
      version: 7,
      value: rawRun
    },
    {
      key: { machine: 'local-engine', kind: 'step', id: 'step-3' },
      version: 2,
      value: { ...rawSteps[2], runId: 'run-1' }
    },
    {
      key: { machine: 'local-engine', kind: 'run', id: 'run-done' },
      version: 3,
      value: { id: 'run-done', state: 'cancelled', title: 'Old cancelled run', ownerEpoch: 1 }
    },
    {
      key: { machine: 'local-engine', kind: 'step', id: 'step-done' },
      version: 2,
      value: { id: 'step-done', runId: 'run-done', definitionKey: 'approve', kind: 'gate', state: 'waiting', needsOwner: true }
    }
  ];
  const needItems: EngineItem[] = [
    {
      key: { machine: 'local-engine', kind: 'needs_me', id: 'need-1' },
      version: 1,
      value: { state: 'open', runId: 'run-1', stepId: 'step-3', text: 'Approve merge?' }
    }
  ];
  const inbox = extractOwnerInboxSteps(runItems, needItems);
  assert.equal(inbox.length, 1);
  assert.equal(inbox[0].runId, 'run-1');
  assert.equal(inbox[0].engineStepId, 'step-3');
  assert.equal(inbox[0].reason, 'Approve merge?');
});

test('collectWorkflowRunPages follows workflow/run next cursors, deduplicates steps, stops on repeating cursors, and respects AbortSignal', async () => {
  const seenAfter: Array<string | undefined> = [];
  const pages: Record<string, { run: Record<string, unknown>; steps: Record<string, unknown>[]; next?: string }> = {
    '': {
      run: { id: 'run-big', version: 2, state: 'running', title: 'Large run' },
      steps: [
        { id: 's1', definitionKey: 'step1', kind: 'agent', state: 'succeeded', dependencies: [] },
        { id: 's2', definitionKey: 'step2', kind: 'agent', state: 'succeeded', dependencies: [{ id: 's1' }] }
      ],
      next: 'cursor-1'
    },
    'cursor-1': {
      run: { id: 'run-big', version: 2, state: 'running', title: 'Large run' },
      steps: [
        { id: 's2', definitionKey: 'step2', kind: 'agent', state: 'succeeded', dependencies: [{ id: 's1' }] },
        { id: 's3', definitionKey: 'step3', kind: 'gate', state: 'waiting', needsOwner: true, dependencies: [{ id: 's2' }] }
      ],
      next: 'cursor-2'
    },
    'cursor-2': {
      run: { id: 'run-big', version: 3, state: 'needs_me', title: 'Large run' },
      steps: [
        { id: 's4', definitionKey: 'step4', kind: 'command', state: 'pending', dependencies: [{ id: 's3' }] }
      ]
    }
  };

  const collected = await collectWorkflowRunPages(async (after) => {
    seenAfter.push(after);
    return pages[after ?? ''];
  });
  assert.ok(collected);
  assert.deepEqual(seenAfter, [undefined, 'cursor-1', 'cursor-2']);
  assert.equal(collected.run?.version, 3);
  assert.deepEqual(
    collected.steps.map((s) => s.id),
    ['s1', 's2', 's3', 's4']
  );

  // Non-advancing / repeating cursor stops safely instead of looping forever.
  let repeatCalls = 0;
  const nonAdvancing = await collectWorkflowRunPages(async () => {
    repeatCalls += 1;
    return {
      run: { id: 'run-loop', version: 1, state: 'running' },
      steps: [{ id: `s-${repeatCalls}`, definitionKey: `k-${repeatCalls}`, kind: 'agent', state: 'pending' }],
      next: 'stuck-cursor'
    };
  });
  assert.ok(nonAdvancing);
  assert.equal(repeatCalls, 2);

  // AbortSignal stops pagination mid-flight without requesting further pages.
  const controller = new AbortController();
  let abortCalls = 0;
  const aborted = await collectWorkflowRunPages(async () => {
    abortCalls += 1;
    controller.abort();
    return {
      run: { id: 'run-abort', version: 1, state: 'running' },
      steps: [{ id: 's1', definitionKey: 'k1', kind: 'agent', state: 'pending' }],
      next: 'cursor-next'
    };
  }, controller.signal);
  assert.equal(aborted, null);
  assert.equal(abortCalls, 1);
});

test('supportedWorkflowWaitingActions and buildWorkflowStepDecisionCommand match WorkflowControlTransitions.StepControl', () => {
  // Non-gate recovery waits expose retry + stop ONLY and reject approve.
  for (const outcomeReason of ['session_lost', 'timed_out', 'interrupted', 'command_uncertain']) {
    const actions = supportedWorkflowWaitingActions({ stepKind: 'agent', outcomeReason, scopeGranted: false });
    assert.deepEqual(
      actions.map((a) => a.decision),
      ['retry', 'stop'],
      `expected retry+stop for ${outcomeReason}`
    );
    assert.deepEqual(
      buildWorkflowStepDecisionCommand({
        stepId: 'step-9',
        stepKind: 'agent',
        outcomeReason,
        scopeGranted: false,
        decision: 'retry',
        reply: null
      }),
      { kind: 'decide_workflow_step', stepId: 'step-9', decision: 'retry', reply: null }
    );
    assert.throws(
      () =>
        buildWorkflowStepDecisionCommand({
          stepId: 'step-9',
          stepKind: 'agent',
          outcomeReason,
          scopeGranted: false,
          decision: 'approve',
          reply: null
        }),
      /not supported/i
    );
  }

  // Command policy wait allows approve/deny/stop and rejects retry.
  assert.deepEqual(
    supportedWorkflowWaitingActions({ stepKind: 'command', outcomeReason: 'policy', scopeGranted: false }).map((a) => a.decision),
    ['approve', 'deny', 'stop']
  );
  assert.deepEqual(
    buildWorkflowStepDecisionCommand({
      stepId: 'step-cmd',
      stepKind: 'command',
      outcomeReason: 'policy',
      decision: 'approve',
      reply: null
    }),
    { kind: 'decide_workflow_step', stepId: 'step-cmd', decision: 'approve', reply: null }
  );

  // Scope-required wait with scopeGranted=true exposes continue + stop; without grant exposes only stop.
  assert.deepEqual(
    supportedWorkflowWaitingActions({ stepKind: 'agent', outcomeReason: 'scope_required', scopeGranted: true }).map((a) => a.decision),
    ['continue', 'stop']
  );
  assert.deepEqual(
    buildWorkflowStepDecisionCommand({
      stepId: 'step-scope',
      stepKind: 'agent',
      outcomeReason: 'scope_required',
      scopeGranted: true,
      decision: 'continue',
      reply: null
    }),
    { kind: 'decide_workflow_step', stepId: 'step-scope', decision: 'continue', reply: null }
  );
  assert.deepEqual(
    supportedWorkflowWaitingActions({ stepKind: 'agent', outcomeReason: 'scope_required', scopeGranted: false }).map((a) => a.decision),
    ['stop']
  );

  // Command preparation_stale wait supports only cancel/stop.
  assert.deepEqual(
    supportedWorkflowWaitingActions({ stepKind: 'command', outcomeReason: 'preparation_stale', scopeGranted: false }).map((a) => a.decision),
    ['stop']
  );
});

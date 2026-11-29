import assert from 'node:assert/strict';
import test from 'node:test';
import type { EngineItem } from '@/shared/api';
import {
  extractOwnerInboxSteps,
  mapEngineHistoryItems,
  mapEngineReceiptToReviewReport,
  mapEngineRunAndSteps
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

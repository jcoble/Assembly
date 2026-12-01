import assert from 'node:assert/strict';
import test from 'node:test';

import type { ChildTranscriptEntryDto } from '../api/agentsSocket.ts';
import {
  applyLiveTranscriptTail,
  classifyToolCategory,
  groupAgentTranscriptEntries,
  mergeTranscriptEntries,
  retainShiftedOlderEntries
} from './agentTranscriptGroups.ts';

test('groupAgentTranscriptEntries collapses consecutive tools with duration and category summary', () => {
  const entries: ChildTranscriptEntryDto[] = [
    { seq: 1, role: 'user', text: 'Check the build and fix lint issues', createdAtMs: 100_000 },
    {
      seq: 2,
      role: 'tool',
      text: 'pnpm --dir web check',
      toolName: 'Bash',
      toolKind: 'execute',
      toolState: 'completed',
      command: 'pnpm --dir web check',
      durationMs: 4_000,
      createdAtMs: 105_000
    },
    {
      seq: 3,
      role: 'tool',
      text: 'web/src/pages/agents/ui/AgentsPage.svelte',
      toolName: 'Read',
      toolKind: 'read',
      toolState: 'completed',
      createdAtMs: 120_000
    },
    {
      seq: 4,
      role: 'tool',
      text: 'Edited AgentsPage.svelte',
      toolName: 'Edit',
      toolKind: 'edit',
      toolState: 'completed',
      createdAtMs: 250_000
    },
    {
      seq: 5,
      role: 'tool',
      text: 'bash scripts/lint.sh',
      toolName: 'Bash',
      toolKind: 'execute',
      toolState: 'completed',
      command: 'bash scripts/lint.sh',
      durationMs: 12_000,
      createdAtMs: 423_000 // span from 105_000 -> 423_000 = 318s = 5m 18s
    },
    {
      seq: 6,
      role: 'assistant',
      text: '## Done\n\nAll lint gates pass.',
      createdAtMs: 425_000
    },
    {
      seq: 7,
      role: 'error',
      text: 'Remote host disconnected',
      createdAtMs: 426_000
    }
  ];

  const grouped = groupAgentTranscriptEntries(entries);
  assert.equal(grouped.length, 4);
  assert.equal(grouped[0].kind, 'user');
  assert.equal(grouped[1].kind, 'tool-group');
  assert.equal(grouped[2].kind, 'assistant');
  assert.equal(grouped[3].kind, 'error');

  if (grouped[1].kind !== 'tool-group') throw new Error('expected tool-group');
  assert.equal(grouped[1].items.length, 4);
  assert.equal(grouped[1].firstSeq, 2);
  assert.equal(grouped[1].lastSeq, 5);
  assert.equal(grouped[1].endedAtMs - grouped[1].startedAtMs, 318_000);
  assert.deepEqual(
    grouped[1].items.map((item) => item.category),
    ['command', 'read', 'edit', 'command']
  );
  assert.equal(grouped[1].running, false);
  assert.equal(grouped[1].failedCount, 0);
  assert.equal(grouped[1].items[0].command, 'pnpm --dir web check');
});

test('running and failed tool groups surface live working state and fallback tool-name categories', () => {
  assert.equal(classifyToolCategory(null, 'run_command'), 'command');
  assert.equal(classifyToolCategory(null, 'Grep'), 'search');
  assert.equal(classifyToolCategory(null, 'Write'), 'edit');

  const grouped = groupAgentTranscriptEntries([
    {
      seq: 10,
      role: 'tool',
      text: 'rg "foo" web/src',
      toolName: 'Grep',
      toolState: 'failed',
      createdAtMs: 1_000
    },
    {
      seq: 11,
      role: 'tool',
      text: 'dotnet test',
      toolName: 'Bash',
      toolState: 'started',
      createdAtMs: 5_000
    }
  ]);

  assert.equal(grouped.length, 1);
  const group = grouped[0];
  assert.equal(group.kind, 'tool-group');
  if (group.kind !== 'tool-group') return;
  assert.equal(group.running, true);
  assert.equal(group.failedCount, 1);
  assert.deepEqual(
    group.items.map((item) => item.category),
    ['search', 'command']
  );
});

test('mergeTranscriptEntries prepends older pages deduplicated in ascending seq order', () => {
  const merged = mergeTranscriptEntries(
    [
      { seq: 1, role: 'user', text: 'first', createdAtMs: 10 },
      { seq: 2, role: 'assistant', text: 'stale-2', createdAtMs: 20 }
    ],
    [
      { seq: 2, role: 'assistant', text: 'fresh-2', createdAtMs: 21 },
      { seq: 3, role: 'assistant', text: 'third', createdAtMs: 30 }
    ]
  );

  assert.deepEqual(
    merged.map((e) => ({ seq: e.seq, text: e.text })),
    [
      { seq: 1, text: 'first' },
      { seq: 2, text: 'fresh-2' },
      { seq: 3, text: 'third' }
    ]
  );
});

test('applyLiveTranscriptTail drops superseded streaming/tool seq advances unless older history was explicitly loaded', () => {
  // No older pages loaded: a streaming delta or started tool at seq 1 advancing to seq 2 must replace cleanly without duplicating.
  const nextAfterAdvance: ChildTranscriptEntryDto[] = [
    { seq: 2, role: 'tool', text: 'pnpm test', toolName: 'Bash', toolState: 'completed', createdAtMs: 20 }
  ];
  assert.deepEqual(applyLiveTranscriptTail([], nextAfterAdvance), nextAfterAdvance);

  // Explicitly loaded older history IS preserved strictly before the refreshed live tail.
  const loadedOlder: ChildTranscriptEntryDto[] = [
    { seq: 1, role: 'user', text: 'initial prompt', createdAtMs: 10 },
    { seq: 2, role: 'assistant', text: 'older reply', createdAtMs: 20 }
  ];
  const refreshedTail: ChildTranscriptEntryDto[] = [
    { seq: 2, role: 'assistant', text: 'older reply refreshed', createdAtMs: 20 },
    { seq: 3, role: 'assistant', text: 'newest reply', createdAtMs: 30 }
  ];
  assert.deepEqual(
    applyLiveTranscriptTail(loadedOlder, refreshedTail).map((e) => ({ seq: e.seq, text: e.text })),
    [
      { seq: 1, text: 'initial prompt' },
      { seq: 2, text: 'older reply refreshed' },
      { seq: 3, text: 'newest reply' }
    ]
  );
});

test('retainShiftedOlderEntries preserves immutable shifted messages when older history is loaded without duplicating unpromoted live deltas', () => {
  // Invariant 1: When earlier history (1..200) was loaded and the rolling 200-entry live tail
  // (201..400) advances to (202..401), immutable entry 201 is promoted and preserved (while any
  // mutable running tool or open streaming delta below 202 is NOT promoted).
  const loadedOlder: ChildTranscriptEntryDto[] = [
    { seq: 1, role: 'user', text: 'first prompt', createdAtMs: 10 },
    { seq: 200, role: 'assistant', text: 'reply 200', createdAtMs: 200 }
  ];
  const previousEntries: ChildTranscriptEntryDto[] = [
    ...loadedOlder,
    { seq: 201, role: 'assistant', text: 'immutable message 201', createdAtMs: 201 },
    {
      seq: 201.5,
      role: 'tool',
      text: 'in-flight tool superseded later',
      toolName: 'Bash',
      toolState: 'running',
      createdAtMs: 201
    },
    { seq: 202, role: 'assistant', text: 'reply 202', createdAtMs: 202 },
    { seq: 400, role: 'assistant', text: 'reply 400', createdAtMs: 400 }
  ];
  const nextLive: ChildTranscriptEntryDto[] = [
    { seq: 202, role: 'assistant', text: 'reply 202', createdAtMs: 202 },
    { seq: 400, role: 'assistant', text: 'reply 400', createdAtMs: 400 },
    { seq: 401, role: 'assistant', text: 'new live reply 401', createdAtMs: 401 }
  ];

  const updatedOlder = retainShiftedOlderEntries(loadedOlder, previousEntries, nextLive);
  const combined = applyLiveTranscriptTail(updatedOlder, nextLive);
  assert.deepEqual(
    combined.map((e) => e.seq),
    [1, 200, 201, 202, 400, 401]
  );
  assert.equal(combined.find((e) => e.seq === 201)?.text, 'immutable message 201');

  // Invariant 2: When NO earlier history was loaded, a superseded streaming/running entry at
  // seq 5 is NOT promoted or duplicated when the live tail advances to seq 6.
  const previousLiveOnly: ChildTranscriptEntryDto[] = [
    { seq: 5, role: 'assistant', text: 'partial stream', toolState: 'streaming', createdAtMs: 50 }
  ];
  const nextLiveAfterAdvance: ChildTranscriptEntryDto[] = [
    { seq: 6, role: 'assistant', text: 'final committed message', createdAtMs: 60 }
  ];
  const unchangedOlder = retainShiftedOlderEntries([], previousLiveOnly, nextLiveAfterAdvance);
  assert.deepEqual(unchangedOlder, []);
  assert.deepEqual(
    applyLiveTranscriptTail(unchangedOlder, nextLiveAfterAdvance).map((e) => e.seq),
    [6]
  );
});

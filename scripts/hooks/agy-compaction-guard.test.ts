import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { appendFileSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { evaluateCompactionGuard } from './agy-compaction-guard.ts';
import { readGuardState, writeGuardState } from './agy-guard-state.ts';
import { evaluateSessionStart, LIVE_RUNBOOK_UUID } from './agy-session-start.ts';

function makeTempDir(prefix: string): string {
  return mkdtempSync(join(tmpdir(), prefix));
}

test('agy-session-start detects repo, branch, and TSK-XXXX with a compact <1KB universal card', () => {
  const repo = makeTempDir('agy-session-start-');
  try {
    execFileSync('git', ['-C', repo, 'init', '-q', '-b', 'lane/tsk-1761-unified-workflow']);
    const out = evaluateSessionStart({ conversationId: 'conv-start', cwd: repo });
    assert.equal(out.injectSteps.length, 1);
    const card = out.injectSteps[0].systemMessage.systemMessage;
    assert.ok(Buffer.byteLength(card, 'utf8') < 1024, `expected <1024 bytes, got ${Buffer.byteLength(card, 'utf8')}`);
    assert.match(card, /lane\/tsk-1761-unified-workflow/);
    assert.match(card, /TSK-1761/);
    assert.match(card, new RegExp(LIVE_RUNBOOK_UUID));
    assert.match(card, /Notion is the sole source of truth/);
    assert.match(card, /\[TSK-XXXX\] - /);
    assert.match(card, /<= 600 lines/);
    assert.match(card, /3-Kind/);
    assert.doesNotMatch(card, /you are the orchestrator/i);
  } finally {
    rmSync(repo, { recursive: true, force: true });
  }
});

test('agy-compaction-guard never injects on normal turns and ignores escaped CHECKPOINT strings', () => {
  const dir = makeTempDir('agy-compact-normal-');
  try {
    const transcript = join(dir, 'transcript.jsonl');
    writeFileSync(
      transcript,
      [
        JSON.stringify({ type: 'USER_INPUT', text: 'hello' }),
        JSON.stringify({ type: 'TOOL_CALL', args: { text: 'escaped "type":"CHECKPOINT" literal' } })
      ].join('\n') + '\n'
    );

    const first = evaluateCompactionGuard(
      { conversationId: 'conv-1', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.deepEqual(first, {});
    const state1 = readGuardState('conv-1', dir);
    assert.ok(state1.offset > 0);
    assert.equal(state1.checkpointCount, 0);

    // Same file size hits O(1) stat fast path and still emits empty output.
    const fast = evaluateCompactionGuard(
      { conversationId: 'conv-1', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.deepEqual(fast, {});

    // Normal growth without a CHECKPOINT step produces no injection.
    appendFileSync(transcript, JSON.stringify({ type: 'MODEL_RESPONSE', text: 'done' }) + '\n');
    const second = evaluateCompactionGuard(
      { conversationId: 'conv-1', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.deepEqual(second, {});
    assert.ok(readGuardState('conv-1', dir).offset > state1.offset);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('agy-compaction-guard injects once per checkpoint and recommends handoff at >= 4 checkpoints', () => {
  const dir = makeTempDir('agy-compact-trigger-');
  try {
    const transcript = join(dir, 'transcript.jsonl');
    writeFileSync(transcript, JSON.stringify({ type: 'USER_INPUT', text: 'start' }) + '\n');
    assert.deepEqual(
      evaluateCompactionGuard({ conversationId: 'conv-2', transcriptPath: transcript }, { stateDir: dir }),
      {}
    );

    // Append 1st checkpoint.
    appendFileSync(transcript, JSON.stringify({ type: 'CHECKPOINT', summary: 'c1' }) + '\n');
    const c1 = evaluateCompactionGuard({ conversationId: 'conv-2', transcriptPath: transcript }, { stateDir: dir });
    assert.equal(c1.injectSteps?.length, 1);
    const msg1 = c1.injectSteps![0].systemMessage.systemMessage;
    assert.match(msg1, /checkpoint #1/);
    assert.match(msg1, new RegExp(LIVE_RUNBOOK_UUID));
    assert.doesNotMatch(msg1, /fresh session/i);

    // Next turn with no new checkpoint injects nothing.
    assert.deepEqual(
      evaluateCompactionGuard({ conversationId: 'conv-2', transcriptPath: transcript }, { stateDir: dir }),
      {}
    );

    // Append 3 more checkpoints -> total 4 -> handoff recommendation appears.
    appendFileSync(
      transcript,
      [
        JSON.stringify({ type: 'CHECKPOINT', summary: 'c2' }),
        JSON.stringify({ type: 'CHECKPOINT', summary: 'c3' }),
        JSON.stringify({ type: 'CORTEX_STEP_TYPE_CHECKPOINT', summary: 'c4' })
      ].join('\n') + '\n'
    );
    const c4 = evaluateCompactionGuard({ conversationId: 'conv-2', transcriptPath: transcript }, { stateDir: dir });
    assert.equal(c4.injectSteps?.length, 1);
    const msg4 = c4.injectSteps![0].systemMessage.systemMessage;
    assert.match(msg4, /checkpoint #4/);
    assert.match(msg4, /fresh session/i);
    assert.equal(readGuardState('conv-2', dir).checkpointCount, 4);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('agy-compaction-guard resets cleanly on transcript truncation and reminds on pending Notion follow-up', () => {
  const dir = makeTempDir('agy-compact-reset-');
  try {
    const transcript = join(dir, 'transcript.jsonl');
    writeFileSync(transcript, 'x'.repeat(200) + '\n');
    evaluateCompactionGuard({ conversationId: 'conv-3', transcriptPath: transcript }, { stateDir: dir });

    // Truncate transcript with a fresh checkpoint.
    writeFileSync(transcript, JSON.stringify({ type: 'CHECKPOINT' }) + '\n');
    const afterTrunc = evaluateCompactionGuard(
      { conversationId: 'conv-3', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.equal(afterTrunc.injectSteps?.length, 1);
    assert.equal(readGuardState('conv-3', dir).checkpointCount, 1);

    // Even when transcript size is unchanged, pendingTaskStamp/pendingTaskBody triggers reminder.
    writeGuardState(
      'conv-3',
      { ...readGuardState('conv-3', dir), pendingTaskStamp: true, pendingTaskBody: true },
      dir
    );
    const pending = evaluateCompactionGuard(
      { conversationId: 'conv-3', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.equal(pending.injectSteps?.length, 1);
    const msg = pending.injectSteps![0].systemMessage.systemMessage;
    assert.match(msg, /\[TSK-XXXX\] - <Title>/);
    assert.match(msg, /API-update-page-markdown/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('agy-compaction-guard preserves partial-line boundary so split CHECKPOINT lines are never skipped', () => {
  const dir = makeTempDir('agy-compact-partial-');
  try {
    const transcript = join(dir, 'transcript.jsonl');
    const firstLine = JSON.stringify({ type: 'USER_INPUT', text: 'héllo' }) + '\n';
    writeFileSync(transcript, firstLine);
    assert.deepEqual(
      evaluateCompactionGuard({ conversationId: 'conv-partial', transcriptPath: transcript }, { stateDir: dir }),
      {}
    );
    const offsetAfterLine1 = readGuardState('conv-partial', dir).offset;
    assert.equal(offsetAfterLine1, Buffer.byteLength(firstLine, 'utf8'));

    // Mid-line flush: one complete normal line plus first half of a CHECKPOINT line (no trailing newline).
    const line2 = JSON.stringify({ type: 'MODEL_RESPONSE', text: 'ok' }) + '\n';
    appendFileSync(transcript, line2 + '{"type":"CHECK');
    const mid = evaluateCompactionGuard(
      { conversationId: 'conv-partial', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.deepEqual(mid, {});
    assert.equal(readGuardState('conv-partial', dir).offset, offsetAfterLine1 + Buffer.byteLength(line2, 'utf8'));
    assert.equal(readGuardState('conv-partial', dir).checkpointCount, 0);

    // Remaining half of the CHECKPOINT line flushes later -> detected without skipping.
    appendFileSync(transcript, 'POINT","summary":"split"}\n');
    const completed = evaluateCompactionGuard(
      { conversationId: 'conv-partial', transcriptPath: transcript },
      { stateDir: dir }
    );
    assert.equal(completed.injectSteps?.length, 1);
    assert.match(completed.injectSteps![0].systemMessage.systemMessage, /checkpoint #1/);
    assert.equal(readGuardState('conv-partial', dir).checkpointCount, 1);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

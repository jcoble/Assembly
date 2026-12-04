import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { writeGuardState } from './agy-guard-state.ts';
import { evaluatePreToolUse } from './agy-pre-tool.ts';
import { evaluateStopGuard } from './agy-stop-guard.ts';

test('agy-stop-guard allows immediately when not NO_TOOL_CALL, when continuationActive, or when not fullyIdle', () => {
  const dir = mkdtempSync(join(tmpdir(), 'agy-stop-guard-'));
  try {
    writeGuardState('conv-stop-1', { offset: 0, checkpointCount: 0, pendingTaskStamp: true, pendingTaskBody: true }, dir);

    assert.deepEqual(
      evaluateStopGuard({ conversationId: 'conv-stop-1', terminationReason: 'USER_CANCELED', fullyIdle: true, continuationActive: false }, { stateDir: dir }),
      {}
    );
    assert.deepEqual(
      evaluateStopGuard({ conversationId: 'conv-stop-1', terminationReason: 'ERROR', fullyIdle: true, continuationActive: false }, { stateDir: dir }),
      {}
    );
    assert.deepEqual(
      evaluateStopGuard({ conversationId: 'conv-stop-1', terminationReason: 'NO_TOOL_CALL', fullyIdle: true, continuationActive: true }, { stateDir: dir }),
      {}
    );
    assert.deepEqual(
      evaluateStopGuard({ conversationId: 'conv-stop-1', terminationReason: 'NO_TOOL_CALL', fullyIdle: false, continuationActive: false }, { stateDir: dir }),
      {}
    );
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('agy-stop-guard blocks clean idle stop until Notion task stamp and body are completed', () => {
  const dir = mkdtempSync(join(tmpdir(), 'agy-stop-lifecycle-'));
  const convId = 'conv-stop-lifecycle';
  const idleStop = {
    conversationId: convId,
    terminationReason: 'NO_TOOL_CALL',
    fullyIdle: true,
    continuationActive: false
  };
  try {
    // 1. Clean state allows stop.
    assert.deepEqual(evaluateStopGuard(idleStop, { stateDir: dir }), {});

    // 2. API-post-page without [TSK-XXXX] stamp and empty children is allowed, but arms Stop guard.
    const createRes = evaluatePreToolUse(
      {
        conversationId: convId,
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-post-page',
            Arguments: {
              parent: { database_id: '6950f6d3-79d0-4821-b59f-a2a813d43e78' },
              properties: {
                Name: { title: [{ text: { content: 'Unified workflow hardening' } }] },
                Status: { select: { name: 'To Do' } },
                Project: { relation: [{ id: '409394b0-689d-8197-a38e-fdfb8d400f84' }] }
              }
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(createRes.decision, 'allow');

    const stopBoth = evaluateStopGuard(idleStop, { stateDir: dir });
    assert.equal(stopBoth.decision, 'continue');
    assert.match(stopBoth.reason ?? '', /\[TSK-XXXX\] - <Title>/);
    assert.match(stopBoth.reason ?? '', /API-update-page-markdown/);

    // 3. Stamping the title clears pendingTaskStamp; body is still pending.
    evaluatePreToolUse(
      {
        conversationId: convId,
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-patch-page',
            Arguments: {
              page_id: 'page-1',
              properties: {
                Name: { title: [{ text: { content: '[TSK-1761] - Unified workflow hardening' } }] }
              }
            }
          }
        }
      },
      { stateDir: dir }
    );
    const stopBodyOnly = evaluateStopGuard(idleStop, { stateDir: dir });
    assert.equal(stopBodyOnly.decision, 'continue');
    assert.match(stopBodyOnly.reason ?? '', /empty body/i);

    // 4. Populating body clears pendingTaskBody -> Stop now allows cleanly.
    evaluatePreToolUse(
      {
        conversationId: convId,
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-update-page-markdown',
            Arguments: {
              page_id: 'page-1',
              type: 'replace_content',
              replace_content: { new_str: '## Spec\nFull task details.' }
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.deepEqual(evaluateStopGuard(idleStop, { stateDir: dir }), {});
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import {
  agentActivityRowsFromSources,
  nativeSubagentLabel,
  nativeSubagentStatus
} from './agentActivityModel.ts';

describe('agentActivityModel — provider-native sub-agent merging (Bug 1)', () => {
  it('merges provider-native sub-agents with MCP helpers, keeping isHelper=false for native rows', () => {
    const rows = agentActivityRowsFromSources({
      parentSessionId: 'parent-1',
      sessions: [
        {
          id: 'helper-1',
          title: 'MCP Helper',
          parentSessionId: 'parent-1',
          machine: 'workbox-test',
          provider: 'claude',
          status: 'idle',
          updatedAt: 5_000
        }
      ],
      engineChildren: [],
      nativeSubagents: [
        {
          childId: 'a60b31c9474a669c0',
          itemId: 'subagent:a60b31c9474a669c0',
          title: 'Run pwd check',
          description: 'general-purpose',
          state: 'idle',
          stopReason: 'end_turn',
          error: null,
          seq: 12,
          updatedAtMs: 7_000,
          provider: 'claude'
        },
        {
          childId: '01a23061-895b-7670-b1ad-aa5477e336f5',
          itemId: 'subagent:parent:subagent:01a23061-895b-7670-b1ad-aa5477e336f5',
          title: '',
          description: null,
          state: 'running',
          stopReason: null,
          error: null,
          seq: 15,
          updatedAtMs: 9_000,
          provider: 'codex'
        }
      ],
      parentMachine: 'workbox-test',
      waitingSessionIds: new Set(),
      localMachine: 'local-engine-1'
    });

    assert.equal(rows.length, 3);

    // Newest first: running Codex native subagent, completed Claude native subagent, MCP helper.
    assert.equal(rows[0].childId, '01a23061-895b-7670-b1ad-aa5477e336f5');
    assert.equal(rows[0].label, 'Sub-agent (01a23061)');
    assert.equal(rows[0].status, 'working');
    assert.equal(rows[0].isHelper, false);
    assert.equal(rows[0].machine, 'workbox-test');
    assert.equal(rows[0].seq, 15);

    assert.equal(rows[1].childId, 'a60b31c9474a669c0');
    assert.equal(rows[1].label, 'Run pwd check');
    assert.equal(rows[1].status, 'done');
    assert.equal(rows[1].isHelper, false);
    assert.equal(rows[1].activity, 'general-purpose · claude');

    assert.equal(rows[2].childId, 'helper-1');
    assert.equal(rows[2].isHelper, true);
  });

  it('never overwrites an MCP helper session with a native row sharing the same childId', () => {
    const rows = agentActivityRowsFromSources({
      parentSessionId: 'parent-1',
      sessions: [
        {
          id: 'shared-id',
          title: 'Helper Chat',
          parentSessionId: 'parent-1',
          provider: 'codex',
          status: 'working',
          updatedAt: 4_000
        }
      ],
      engineChildren: [],
      nativeSubagents: [
        {
          childId: 'shared-id',
          title: 'Duplicate Card',
          state: 'idle',
          seq: 10,
          updatedAtMs: 9_000
        }
      ],
      waitingSessionIds: new Set(),
      localMachine: 'local-engine-1'
    });

    assert.equal(rows.length, 1);
    assert.equal(rows[0].isHelper, true);
    assert.equal(rows[0].label, 'Helper Chat');
  });

  it('maps native sub-agent states and fallback labels cleanly', () => {
    assert.equal(nativeSubagentStatus({ state: 'running', stopReason: null, error: null }), 'working');
    assert.equal(nativeSubagentStatus({ state: 'requires_action', stopReason: null, error: null }), 'waiting');
    assert.equal(nativeSubagentStatus({ state: 'idle', stopReason: 'end_turn', error: null }), 'done');
    assert.equal(nativeSubagentStatus({ state: 'idle', stopReason: 'cancelled', error: null }), 'stopped');
    assert.equal(nativeSubagentStatus({ state: 'idle', stopReason: 'error', error: 'Boom' }), 'failed');
    assert.equal(nativeSubagentStatus({ state: 'unknown', stopReason: null, error: null }), 'idle');

    assert.equal(nativeSubagentLabel({ childId: 'abc123456789', title: '  ', description: 'Explore' }), 'Explore');
    assert.equal(nativeSubagentLabel({ childId: 'abc123456789', title: '', description: null }), 'Sub-agent (abc12345)');
  });
});

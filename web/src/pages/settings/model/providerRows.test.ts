import assert from 'node:assert/strict';
import { test } from 'node:test';
import { buildMachineProviderRows } from './providerRows.ts';

test('agents with empty default accountContext still produce a valid entityId and canCheck', () => {
  const rows = buildMachineProviderRows(
    [],
    [
      {
        id: 'antigravity',
        name: 'Antigravity',
        targetId: 't-agy',
        accountContext: '',
        providerTargetId: 'antigravity/',
        icon: 'icons/rocket.svg'
      },
      {
        id: 'codex',
        name: 'Codex',
        targetId: 't-codex',
        accountContext: '',
        providerTargetId: 'codex/',
        icon: 'icons/square-terminal.svg'
      }
    ],
    { 'codex-acp': '2.12.1' }
  );

  assert.equal(rows.length, 2);
  assert.equal(rows[0].id, 'antigravity');
  assert.equal(rows[0].entityId, 'antigravity/');
  assert.equal(rows[0].canCheck, true);
  assert.equal(rows[0].icon, 'icons/rocket.svg');

  assert.equal(rows[1].id, 'codex');
  assert.equal(rows[1].entityId, 'codex/');
  assert.equal(rows[1].canCheck, true);
  assert.equal(rows[1].adapterVersion, '2.12.1');
});

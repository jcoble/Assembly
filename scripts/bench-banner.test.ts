import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { promisify } from 'node:util';
import {
  blockedFromHostStatus,
  collectHostStatus,
  parseHostProbeOutput,
} from './drive/bench-banner.ts';

const exec = promisify(execFile);

test('parseHostProbeOutput classifies claude, codex, agy auth states and agents.json IDs', () => {
  const output = [
    'CLI\tclaude\tRC:0\t2.1.332 (Claude Code)\t{"loggedIn":true,"authMethod":"claude.ai"}',
    'CLI\tcodex\tRC:1\tcodex-cli 0.172.0\tNot logged in',
    'CLI\tagy\tFILE_OK\t1.5.20\t',
    'AGENTS\tOK\tantigravity,claude,codex',
  ].join('\n');

  const parsed = parseHostProbeOutput(output);
  assert.deepEqual(parsed.agentIds, ['antigravity', 'claude', 'codex']);
  assert.equal(parsed.agentsFileStatus, 'ok');
  assert.deepEqual(parsed.clis.map(c => [c.cli, c.version, c.auth]), [
    ['claude', '2.1.332 (Claude Code)', 'SIGNED IN'],
    ['codex', 'codex-cli 0.172.0', 'NOT SIGNED IN'],
    ['agy', '1.5.20', 'SIGNED IN'],
  ]);
});

test('parseHostProbeOutput handles missing CLIs, loggedIn:false, and missing/invalid agents.json without throwing', () => {
  const output = [
    'CLI\tclaude\tRC:0\t2.1.332\t{"loggedIn":false}',
    'CLI\tcodex\tMISSING\t\t',
    'CLI\tagy\tFILE_MISSING\t1.5.20\tno oauth token file',
    'AGENTS\tMISSING\t',
  ].join('\n');

  const parsed = parseHostProbeOutput(output);
  assert.equal(parsed.agentsFileStatus, 'missing');
  assert.deepEqual(parsed.agentIds, []);
  assert.deepEqual(parsed.clis.map(c => [c.cli, c.auth]), [
    ['claude', 'NOT SIGNED IN'],
    ['codex', 'MISSING'],
    ['agy', 'NOT SIGNED IN'],
  ]);
});

test('collectHostStatus degrades cleanly without failing startup when a probe fails', async () => {
  const status = await collectHostStatus(
    { kind: 'remote', sshHost: 'workbox-test', remoteAgentsRelPath: 'assembly-dotnet-lane/serve/agents.json' },
    async () => { throw new Error('ssh timed out'); },
  );
  assert.equal(status.agentsFileStatus, 'missing');
  assert.deepEqual(status.clis.map(c => c.auth), ['MISSING', 'MISSING', 'MISSING']);
});

test('blockedFromHostStatus flags unsigned or missing journey providers without blocking non-journey providers', () => {
  const local = parseHostProbeOutput([
    'CLI\tclaude\tRC:0\t2.1.332\t{"loggedIn":true}',
    'CLI\tcodex\tRC:1\t0.172.0\tNot logged in',
    'CLI\tagy\tFILE_OK\t1.5.20\t',
    'AGENTS\tOK\tclaude,codex',
  ].join('\n'));
  const remote = parseHostProbeOutput([
    'CLI\tclaude\tRC:0\t2.1.330\t{"loggedIn":true}',
    'CLI\tcodex\tRC:0\t0.172.0\tLogged in using ChatGPT',
    'CLI\tagy\tMISSING\t\t',
    'AGENTS\tOK\tclaude,codex',
  ].join('\n'));

  const blocked = blockedFromHostStatus(local, remote);
  assert.deepEqual(Object.keys(blocked), ['codex@local']);
  assert.match(blocked['codex@local'], /Not logged in/);
});

test('collectHostStatus discovers fixture CLIs appended to custom PATH and reads agents.json end-to-end', async () => {
  const root = mkdtempSync(join(tmpdir(), 'bench-banner-path-'));
  try {
    const fakeHome = join(root, 'home');
    const customBin = join(root, 'custom-bin');
    const agentsFile = join(root, 'agents.json');
    mkdirSync(join(fakeHome, '.gemini/antigravity-cli'), { recursive: true });
    mkdirSync(customBin, { recursive: true });

    writeFileSync(join(fakeHome, '.gemini/antigravity-cli/antigravity-oauth-token'), 'oauth-token-bytes');
    writeFileSync(agentsFile, JSON.stringify([{ id: 'claude' }, { id: 'codex' }, { id: 'antigravity' }]));

    writeFileSync(
      join(customBin, 'claude'),
      '#!/usr/bin/env bash\nif [ "$1" = --version ]; then echo "2.1.332 (Fixture)"; else echo \'{"loggedIn":true}\'; fi\n',
      { mode: 0o755 },
    );
    writeFileSync(
      join(customBin, 'codex'),
      '#!/usr/bin/env bash\nif [ "$1" = --version ]; then echo "codex-cli 0.172.0"; else echo "Not logged in" >&2; exit 1; fi\n',
      { mode: 0o755 },
    );
    writeFileSync(
      join(customBin, 'agy'),
      '#!/usr/bin/env bash\nif [ "$1" = --version ]; then echo "1.5.20"; fi\n',
      { mode: 0o755 },
    );

    const status = await collectHostStatus(
      { kind: 'local', agentsFile },
      async (tool, args) => (await exec(tool, args, {
        encoding: 'utf8',
        env: {
          HOME: fakeHome,
          PATH: `${customBin}:${dirname(process.execPath)}:/usr/bin:/bin`,
        },
      })).stdout,
    );

    assert.equal(status.agentsFileStatus, 'ok');
    assert.deepEqual(status.agentIds, ['claude', 'codex', 'antigravity']);
    assert.deepEqual(status.clis.map(c => [c.cli, c.version, c.auth]), [
      ['claude', '2.1.332 (Fixture)', 'SIGNED IN'],
      ['codex', 'codex-cli 0.172.0', 'NOT SIGNED IN'],
      ['agy', '1.5.20', 'SIGNED IN'],
    ]);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

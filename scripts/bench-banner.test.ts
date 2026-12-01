import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  blockedFromHostStatus,
  buildHostProbeScript,
  collectHostStatus,
  formatBenchBanner,
  parseHostProbeOutput,
} from './drive/bench-banner.ts';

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

test('formatBenchBanner and blockedFromHostStatus surface exact target, mode, CLIs and agents.json IDs', () => {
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

  const banner = formatBenchBanner({
    mode: 'fresh',
    release: true,
    profile: '/home/user/assembly-dev/worktrees/lane-0123456789abcdef-fresh',
    api: 'http://127.0.0.1:18827',
    display: ':99',
    remoteHost: 'workbox-test',
    remotePort: 9827,
    remoteUnit: 'assembly-dotnet-tsk-1749-verify-harness',
    local,
    remote,
  });
  assert.match(banner, /Mode:\s+--fresh \| release \(embedded web\/build\)/);
  assert.match(banner, /Remote target:\s+workbox-test:9827 \(assembly-dotnet-tsk-1749-verify-harness\.service\)/);
  assert.match(banner, /Local CLIs:\s+claude 2\.1\.332 \(SIGNED IN\) \| codex 0\.172\.0 \(NOT SIGNED IN\) \| agy 1\.5\.20 \(SIGNED IN\)/);
  assert.match(banner, /Remote CLIs:\s+claude 2\.1\.330 \(SIGNED IN\) \| codex 0\.172\.0 \(SIGNED IN\) \| agy MISSING/);
  assert.match(banner, /Local agents\.json:\s+claude, codex/);
  assert.match(banner, /Remote agents\.json:\s+claude, codex/);
});

test('buildHostProbeScript preserves existing PATH entries alongside standard CLI dirs', () => {
  const script = buildHostProbeScript("'/tmp/agents.json'");
  assert.match(script, /export PATH="[^"]*\$\{PATH:\+:\$PATH\}"/);
});

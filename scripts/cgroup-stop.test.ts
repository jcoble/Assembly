import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const stopScript = fileURLToPath(new URL('./cgroup-stop-unit.sh', import.meta.url));

type FixtureOptions = {
  loadState?: string;
  preActive?: string;
  postActive?: string;
  mainPid?: number;
  prePids?: number[];
  nestedPrePids?: number[];
  postPids?: number[];
  psTable?: Record<number, { comm: string; args: string }>;
};

function runCgroupStop(unit: string, opts: FixtureOptions) {
  const root = mkdtempSync(join(tmpdir(), 'cgroup-stop-test-'));
  try {
    const bin = join(root, 'bin');
    const cgroupRoot = join(root, 'cgroup');
    const unitGroup = `/user.slice/user-1000.slice/user@1000.service/app.slice/${unit}.service`;
    const unitDir = join(cgroupRoot, unitGroup);
    const stateFile = join(root, 'stopped');
    mkdirSync(bin, { recursive: true });
    mkdirSync(unitDir, { recursive: true });

    writeFileSync(join(unitDir, 'cgroup.procs'), (opts.prePids ?? []).join('\n') + '\n');
    if (opts.nestedPrePids?.length) {
      const subDir = join(unitDir, 'child-scope');
      mkdirSync(subDir, { recursive: true });
      writeFileSync(join(subDir, 'cgroup.procs'), opts.nestedPrePids.join('\n') + '\n');
    }

    const configPath = join(root, 'config.json');
    writeFileSync(configPath, JSON.stringify({
      loadState: opts.loadState ?? 'loaded',
      preActive: opts.preActive ?? 'active',
      postActive: opts.postActive ?? 'inactive',
      mainPid: opts.mainPid ?? 1000,
      unitGroup,
      unitDir,
      stateFile,
      postPids: opts.postPids ?? [],
      psTable: opts.psTable ?? {},
    }));

    writeFileSync(
      join(bin, 'systemctl'),
      `#!${process.execPath}
const fs = require('node:fs');
const path = require('node:path');
const cfg = JSON.parse(fs.readFileSync(${JSON.stringify(configPath)}, 'utf8'));
const args = process.argv.slice(2);
const stopped = fs.existsSync(cfg.stateFile);
if (args.includes('stop')) {
  fs.writeFileSync(cfg.stateFile, '1');
  fs.rmSync(path.join(cfg.unitDir, 'child-scope'), { recursive: true, force: true });
  if (cfg.postPids.length) {
    fs.writeFileSync(path.join(cfg.unitDir, 'cgroup.procs'), cfg.postPids.join('\\n') + '\\n');
  } else {
    fs.rmSync(cfg.unitDir, { recursive: true, force: true });
  }
  process.exit(0);
}
const pIdx = args.indexOf('-p');
const prop = pIdx >= 0 ? args[pIdx + 1] : '';
if (prop === 'LoadState') console.log(cfg.loadState);
else if (prop === 'ActiveState') console.log(stopped ? cfg.postActive : cfg.preActive);
else if (prop === 'MainPID') console.log(stopped ? '0' : String(cfg.mainPid));
else if (prop === 'ControlGroup') console.log(stopped && !cfg.postPids.length ? '' : cfg.unitGroup);
`,
      { mode: 0o755 },
    );

    writeFileSync(
      join(bin, 'ps'),
      `#!${process.execPath}
const fs = require('node:fs');
const cfg = JSON.parse(fs.readFileSync(${JSON.stringify(configPath)}, 'utf8'));
const args = process.argv.slice(2);
const fmt = args[args.indexOf('-o') + 1];
const pid = Number(args[args.indexOf('-p') + 1]);
const row = cfg.psTable[String(pid)];
if (!row) process.exit(1);
console.log(fmt === 'comm=' ? row.comm : row.args);
`,
      { mode: 0o755 },
    );

    return spawnSync('bash', [stopScript, unit], {
      encoding: 'utf8',
      env: {
        ...process.env,
        PATH: `${bin}:/usr/bin:/bin`,
        CGROUP_ROOT: cgroupRoot,
        CGROUP_STOP_WAIT_TICKS: '2',
        CGROUP_STOP_WAIT_INTERVAL: '0.01',
      },
    });
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

test('clean stop with only MainPID emits no leak warning and exits 0', () => {
  const res = runCgroupStop('assembly-dotnet-probe', {
    mainPid: 4200,
    prePids: [4200],
    postPids: [],
  });
  assert.equal(res.status, 0, res.stderr);
  assert.doesNotMatch(res.stdout + res.stderr, /WARNING:/);
  assert.match(res.stdout, /assembly-dotnet-probe stopped/);
});

test('pre-stop stray child PIDs (including nested sub-cgroups) emit explicit leak warning and stop cleanly', () => {
  const res = runCgroupStop('assembly-dotnet-probe', {
    mainPid: 4200,
    prePids: [4200, 4211],
    nestedPrePids: [4299],
    postPids: [],
    psTable: {
      4211: { comm: 'bash', args: '/bin/bash -l' },
      4299: { comm: 'node', args: 'node /home/user/adapters/claude-agent-acp/dist/index.js' },
    },
  });
  assert.equal(res.status, 0, res.stderr);
  assert.match(res.stdout, /WARNING: stray child PIDs in assembly-dotnet-probe cgroup before stop:/);
  assert.match(res.stdout, /pid=4211 comm=bash args=\/bin\/bash -l/);
  assert.match(res.stdout, /pid=4299 comm=node args=node \/home\/user\/adapters\/claude-agent-acp\/dist\/index\.js/);
  assert.match(res.stdout, /assembly-dotnet-probe stopped/);
});

test('post-stop lingering PID fails non-zero and lists exact surviving PID', () => {
  const res = runCgroupStop('assembly-dotnet-probe', {
    mainPid: 4200,
    prePids: [4200, 4300],
    postPids: [4300],
    postActive: 'inactive',
    psTable: {
      4300: { comm: 'bash', args: '/bin/bash -l' },
    },
  });
  assert.notEqual(res.status, 0);
  assert.match(res.stderr, /still has 1 lingering PID\(s\) in cgroup after stop/);
  assert.match(res.stderr, /pid=4300 comm=bash args=\/bin\/bash -l/);
});

test('post-stop unit remaining non-inactive fails non-zero', () => {
  const res = runCgroupStop('assembly-dotnet-probe', {
    mainPid: 4200,
    prePids: [4200],
    postPids: [],
    postActive: 'deactivating',
  });
  assert.notEqual(res.status, 0);
  assert.match(res.stderr, /is not inactive after stop \(ActiveState=deactivating\)/);
});

test('unloaded unit reports not loaded with exit code 5', () => {
  const res = runCgroupStop('assembly-dotnet-missing', {
    loadState: 'not-found',
  });
  assert.equal(res.status, 5);
  assert.match(res.stderr, /not loaded/);
});

test('previously crashed unit in failed state with 0 cgroup PIDs stops cleanly and exits 0', () => {
  const res = runCgroupStop('assembly-dotnet-crashed', {
    preActive: 'failed',
    postActive: 'failed',
    mainPid: 0,
    prePids: [],
    postPids: [],
  });
  assert.equal(res.status, 0, res.stderr);
  assert.match(res.stdout, /assembly-dotnet-crashed stopped/);
});

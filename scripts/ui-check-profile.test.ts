import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { freshProfileFor, profileFor } from './seed-dev.ts';

const repoRoot = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '');

function setupUiCheckFixture() {
  const base = mkdtempSync(join(realpathSync(tmpdir()), 'ui-check-profile-test-'));
  const home = join(base, 'home');
  const worktree = join(base, 'worktree');
  const bin = join(base, 'bin');
  mkdirSync(home, { recursive: true });
  mkdirSync(join(worktree, 'scripts'), { recursive: true });
  mkdirSync(join(worktree, 'dotnet/scripts'), { recursive: true });
  mkdirSync(join(worktree, 'dotnet/Assembly.Desktop'), { recursive: true });
  mkdirSync(join(worktree, 'desktop'), { recursive: true });
  mkdirSync(join(worktree, 'web/node_modules'), { recursive: true });
  mkdirSync(bin, { recursive: true });

  writeFileSync(join(worktree, 'desktop/Cargo.toml'), '[package]\nname = "assembly-desktop"\n');
  writeFileSync(join(worktree, 'dotnet/Assembly.Desktop/Assembly.Desktop.csproj'), '<Project/>\n');
  writeFileSync(join(worktree, 'scripts/lane-env.sh'), readFileSync(join(repoRoot, 'scripts/lane-env.sh')));
  writeFileSync(join(worktree, 'scripts/ui-check.sh'), readFileSync(join(repoRoot, 'scripts/ui-check.sh')));
  chmodSync(join(worktree, 'scripts/ui-check.sh'), 0o755);
  writeFileSync(join(worktree, 'scripts/bench.sh'), readFileSync(join(repoRoot, 'scripts/bench.sh')));
  chmodSync(join(worktree, 'scripts/bench.sh'), 0o755);
  writeFileSync(join(worktree, '.lane'), 'LANE_NAME=probe\nLANE_NUMBER=7\n');

  // Stub agents-file.sh: writes minimal agents.json to $2 and records the call.
  writeFileSync(
    join(worktree, 'dotnet/scripts/agents-file.sh'),
    '#!/usr/bin/env bash\nset -euo pipefail\nmkdir -p "$(dirname "$2")"\nprintf \'[{"id":"claude"}]\' > "$2"\n',
    { mode: 0o755 },
  );

  execFileSync('git', ['init', '-q', '-b', 'lane/probe'], { cwd: worktree });

  // Lane data with stub debug & release desktop binaries and backend binary.
  const data = join(home, 'assembly-dotnet-probe');
  mkdirSync(join(data, 'target/debug'), { recursive: true });
  mkdirSync(join(data, 'target/release'), { recursive: true });
  mkdirSync(join(data, 'ui-check/backend'), { recursive: true });

  const makeDesktopStub = (kind: 'debug' | 'release') => {
    const binPath = join(data, 'target', kind, 'assembly-desktop');
    writeFileSync(
      binPath,
      `#!/usr/bin/env bash
printf '%s\\n' "kind=${kind}" "hybrid=\${ASSEMBLY_HYBRID_SHELL:-}" "webview=\${ASSEMBLY_WEBVIEW_URL:-}" "hybrid_url=\${ASSEMBLY_HYBRID_URL:-}" "themes=\${ASSEMBLY_THEMES_DIR:-}" > "$TEST_CAPTURE_DIR/launch.txt"
sleep 30 &
wait
`,
      { mode: 0o755 },
    );
  };
  makeDesktopStub('debug');
  makeDesktopStub('release');
  writeFileSync(join(data, 'ui-check/backend/Assembly.Desktop'), '#!/usr/bin/env bash\nexit 0\n', { mode: 0o755 });

  // Stub free, Xvfb, xdotool, pnpm, curl so ui-check.sh runs end-to-end without touching X11.
  writeFileSync(join(bin, 'free'), '#!/usr/bin/env bash\nprintf "Mem: 32 4 20 0 8 24\\n"\n', { mode: 0o755 });
  writeFileSync(join(bin, 'Xvfb'), '#!/usr/bin/env bash\necho 99 >&3\nexec sleep 30\n', { mode: 0o755 });
  writeFileSync(join(bin, 'xdotool'), '#!/usr/bin/env bash\nif [ "${1:-}" = search ]; then echo 12345; fi\nexit 0\n', { mode: 0o755 });
  writeFileSync(
    join(bin, 'pnpm'),
    '#!/usr/bin/env bash\nprintf "%s\\n" "$*" >> "$TEST_CAPTURE_DIR/pnpm.log"\nsleep 30 &\nprintf "%s\\n" "$!" > "$TEST_CAPTURE_DIR/vite-child.pid.tmp"\nmv "$TEST_CAPTURE_DIR/vite-child.pid.tmp" "$TEST_CAPTURE_DIR/vite-child.pid"\nwait\n',
    { mode: 0o755 },
  );
  writeFileSync(join(bin, 'curl'), '#!/usr/bin/env bash\n[ -s "$TEST_CAPTURE_DIR/vite-child.pid" ]\n', { mode: 0o755 });

  const captureDir = join(base, 'capture');
  mkdirSync(captureDir, { recursive: true });
  const env: NodeJS.ProcessEnv = {
    ...process.env,
    HOME: home,
    PATH: `${bin}:/usr/bin:/bin`,
    TEST_CAPTURE_DIR: captureDir,
    ASSEMBLY_LOCAL_ADAPTERS: '/unused-stub',
  };
  delete env.ASSEMBLY_HYBRID_SHELL;
  delete env.ASSEMBLY_WEBVIEW_URL;
  delete env.ASSEMBLY_HYBRID_URL;
  delete env.ASSEMBLY_HYBRID_PORT;
  delete env.ASSEMBLY_UI_CHECK_RELEASE;
  const cleanup = () => {
    spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: worktree, env });
    rmSync(base, { recursive: true, force: true });
  };
  return { base, home, worktree, data, captureDir, env, cleanup };
}

test('freshProfileFor computes sibling -fresh profile and seed-dev refuses to seed it', () => {
  const f = setupUiCheckFixture();
  try {
    const seeded = profileFor(f.worktree, f.home).home;
    const fresh = freshProfileFor(f.worktree, f.home).home;
    assert.equal(fresh, `${seeded}-fresh`);

    const seedScript = join(repoRoot, 'scripts/seed-dev.ts');
    const refused = spawnSync(process.execPath, [seedScript, '--worktree', f.worktree, '--profile', fresh], {
      encoding: 'utf8',
      env: { ...process.env, HOME: f.home, PATH: '/nonexistent' },
    });
    assert.equal(refused.status, 1);
    assert.match(refused.stderr, /only writes to/);
    assert.equal(existsSync(fresh), false);
  } finally {
    f.cleanup();
  }
});

test('ui-check.sh allowlist rejects arbitrary profiles and symlink aliases while allowing seeded and sibling -fresh', () => {
  const f = setupUiCheckFixture();
  try {
    const seeded = profileFor(f.worktree, f.home).home;
    const fresh = freshProfileFor(f.worktree, f.home).home;

    const forbidden = [
      join(f.home, '.config/assembly'),
      join(f.home, 'assembly-dotnet'),
      join(f.home, 'assembly-dotnet/mac'),
      `${seeded}-other`,
      join(seeded, 'nested'),
      '/tmp/arbitrary-profile',
    ];
    for (const bad of forbidden) {
      const res = spawnSync('bash', ['scripts/ui-check.sh', 'start'], {
        cwd: f.worktree,
        encoding: 'utf8',
        env: { ...f.env, ASSEMBLY_UI_CHECK_PROFILE: bad },
      });
      assert.equal(res.status, 1, `expected rejection for ${bad}`);
      assert.match(res.stderr, /profile must be/);
    }

    // Symlink at the sibling -fresh path pointing to ~/.config/assembly must be refused!
    const liveConfig = join(f.home, '.config/assembly');
    mkdirSync(liveConfig, { recursive: true });
    mkdirSync(join(f.home, 'assembly-dev/worktrees'), { recursive: true });
    symlinkSync(liveConfig, fresh);
    const aliasRefused = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.equal(aliasRefused.status, 1);
    assert.match(aliasRefused.stderr, /profile aliases are refused/);
    rmSync(fresh);

    // Seeded profile keeps its data; --fresh wipes stale files in -fresh and leaves seeded profile intact.
    mkdirSync(seeded, { recursive: true });
    writeFileSync(join(seeded, 'sessions.db'), 'seeded-keep');
    mkdirSync(fresh, { recursive: true });
    writeFileSync(join(fresh, 'stale-from-earlier.db'), 'must-be-wiped');

    const freshStart = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.equal(freshStart.status, 0, freshStart.stderr);
    assert.equal(existsSync(join(fresh, 'stale-from-earlier.db')), false, '--fresh must wipe stale files');
    assert.equal(existsSync(join(fresh, 'agents.json')), true, '--fresh must still install agents.json');
    assert.equal(readFileSync(join(seeded, 'sessions.db'), 'utf8'), 'seeded-keep', 'seeded profile must stay untouched');
    const laneJson = JSON.parse(readFileSync(join(f.data, 'ui-check/backend/lane.json'), 'utf8'));
    assert.equal(laneJson.home, fresh);

    const stopped = spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, encoding: 'utf8', env: f.env });
    assert.equal(stopped.status, 0, stopped.stderr);
  } finally {
    f.cleanup();
  }
});

test('ui-check.sh --release launches release binary without Vite HMR or ASSEMBLY_WEBVIEW_URL, while debug hybrid starts Vite', () => {
  const f = setupUiCheckFixture();
  try {
    const seeded = profileFor(f.worktree, f.home).home;
    mkdirSync(seeded, { recursive: true });

    // --release + ASSEMBLY_HYBRID_SHELL=1 must NOT start Vite and must unset ASSEMBLY_WEBVIEW_URL.
    const rel = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready', '--release'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: {
        ...f.env,
        ASSEMBLY_HYBRID_SHELL: '1',
        ASSEMBLY_WEBVIEW_URL: 'http://stale.invalid/',
        ASSEMBLY_HYBRID_URL: 'http://stale-hybrid.invalid/',
      },
    });
    assert.equal(rel.status, 0, rel.stderr);
    const relLaunch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
    assert.match(relLaunch, /^kind=release$/m);
    assert.match(relLaunch, /^hybrid=1$/m);
    assert.match(relLaunch, /^webview=$/m);
    assert.match(relLaunch, /^hybrid_url=$/m);
    assert.equal(existsSync(join(f.captureDir, 'pnpm.log')), false, '--release must not start Vite dev server');
    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);

    // Debug + ASSEMBLY_HYBRID_SHELL=1 must start Vite and export ASSEMBLY_WEBVIEW_URL.
    const dbg = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: { ...f.env, ASSEMBLY_HYBRID_SHELL: '1' },
    });
    assert.equal(dbg.status, 0, dbg.stderr);
    const dbgLaunch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
    assert.match(dbgLaunch, /^kind=debug$/m);
    assert.match(dbgLaunch, /^hybrid=1$/m);
    assert.match(dbgLaunch, /^webview=http:\/\/127\.0\.0\.1:5187\/$/m);
    assert.equal(existsSync(join(f.captureDir, 'pnpm.log')), true, 'debug hybrid must start Vite dev server');
    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);
  } finally {
    f.cleanup();
  }
});

test('ui-check.sh defaults to hybrid shell enabled unless explicitly set to 0 or false', () => {
  const f = setupUiCheckFixture();
  try {
    const seeded = profileFor(f.worktree, f.home).home;
    mkdirSync(seeded, { recursive: true });

    // 1. Default debug start --ready (ASSEMBLY_HYBRID_SHELL unset): exports ASSEMBLY_HYBRID_SHELL=1,
    // starts Vite on 5180 + LANE_NUMBER, sets ASSEMBLY_WEBVIEW_URL, and stop terminates Vite's process group.
    const dbg = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: { ...f.env, ASSEMBLY_HYBRID_URL: 'http://stale-hybrid.invalid/' },
    });
    assert.equal(dbg.status, 0, dbg.stderr);
    const dbgLaunch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
    assert.match(dbgLaunch, /^kind=debug$/m);
    assert.match(dbgLaunch, /^hybrid=1$/m);
    assert.match(dbgLaunch, /^webview=http:\/\/127\.0\.0\.1:5187\/$/m);
    assert.match(dbgLaunch, /^hybrid_url=$/m);
    assert.equal(existsSync(join(f.captureDir, 'pnpm.log')), true, 'default debug start must launch Vite dev server');
    const stateText = readFileSync(join(f.data, 'ui-check/state'), 'utf8');
    const vitePid = Number(stateText.match(/^vite=(\d+)$/m)?.[1]);
    const viteChildPid = Number(readFileSync(join(f.captureDir, 'vite-child.pid'), 'utf8').trim());
    assert.ok(vitePid > 0, 'state must record Vite PID');
    assert.ok(viteChildPid > 0, 'pnpm stub must record child PID');
    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);
    assert.throws(() => process.kill(vitePid, 0), 'stop must terminate Vite PID');
    assert.throws(() => process.kill(viteChildPid, 0), 'stop must terminate Vite child processes');
    rmSync(join(f.captureDir, 'pnpm.log'));
    rmSync(join(f.captureDir, 'vite-child.pid'));

    // 2. Default --release start --ready (ASSEMBLY_HYBRID_SHELL unset): exports ASSEMBLY_HYBRID_SHELL=1,
    // skips Vite, and unsets ASSEMBLY_WEBVIEW_URL / ASSEMBLY_HYBRID_URL.
    const rel = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready', '--release'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: {
        ...f.env,
        ASSEMBLY_WEBVIEW_URL: 'http://stale.invalid/',
        ASSEMBLY_HYBRID_URL: 'http://stale-hybrid.invalid/',
      },
    });
    assert.equal(rel.status, 0, rel.stderr);
    const relLaunch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
    assert.match(relLaunch, /^kind=release$/m);
    assert.match(relLaunch, /^hybrid=1$/m);
    assert.match(relLaunch, /^webview=$/m);
    assert.match(relLaunch, /^hybrid_url=$/m);
    assert.equal(existsSync(join(f.captureDir, 'pnpm.log')), false, 'default --release must not start Vite dev server');
    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);

    // 3. Explicit ASSEMBLY_HYBRID_SHELL=0 and =false opt out of hybrid shell and skip Vite.
    for (const optOut of ['0', 'false']) {
      const legacy = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready'], {
        cwd: f.worktree,
        encoding: 'utf8',
        env: {
          ...f.env,
          ASSEMBLY_HYBRID_SHELL: optOut,
          ASSEMBLY_WEBVIEW_URL: 'http://stale.invalid/',
          ASSEMBLY_HYBRID_URL: 'http://stale-hybrid.invalid/',
        },
      });
      assert.equal(legacy.status, 0, legacy.stderr);
      const legacyLaunch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
      assert.match(legacyLaunch, /^kind=debug$/m);
      assert.match(legacyLaunch, new RegExp(`^hybrid=${optOut}$`, 'm'));
      assert.match(legacyLaunch, /^webview=$/m);
      assert.match(legacyLaunch, /^hybrid_url=$/m);
      assert.equal(existsSync(join(f.captureDir, 'pnpm.log')), false, `ASSEMBLY_HYBRID_SHELL=${optOut} must not start Vite`);
      assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);
    }
  } finally {
    f.cleanup();
  }
});

test('ui-check.sh exports ASSEMBLY_THEMES_DIR pointing to the current worktree desktop/themes', () => {
  const f = setupUiCheckFixture();
  try {
    const seeded = profileFor(f.worktree, f.home).home;
    mkdirSync(seeded, { recursive: true });
    const started = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--ready'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.equal(started.status, 0, started.stderr);
    const launch = readFileSync(join(f.captureDir, 'launch.txt'), 'utf8');
    assert.match(launch, new RegExp(`^themes=${f.worktree.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}/desktop/themes$`, 'm'));
    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);
  } finally {
    f.cleanup();
  }
});

test('bench.sh up --fresh and ui-check.sh start --fresh refuse active ui-check or live profile locks before wiping', () => {
  const f = setupUiCheckFixture();
  try {
    const fresh = freshProfileFor(f.worktree, f.home).home;

    // 1. Start ui-check.sh --fresh, drop a sentinel file inside -fresh, then verify bench.sh up --fresh fails without wiping.
    const started = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.equal(started.status, 0, started.stderr);
    writeFileSync(join(fresh, 'live-session.db'), 'active-data');

    const benchRefused = spawnSync('bash', ['scripts/bench.sh', 'up', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.notEqual(benchRefused.status, 0);
    assert.match(benchRefused.stderr, /ui-check is already running/);
    assert.equal(readFileSync(join(fresh, 'live-session.db'), 'utf8'), 'active-data', 'bench.sh must not wipe active ui-check -fresh profile');

    assert.equal(spawnSync('bash', ['scripts/ui-check.sh', 'stop'], { cwd: f.worktree, env: f.env }).status, 0);

    // 2. Live backend.lock.pid inside -fresh must block ui-check.sh start --fresh BEFORE wiping anything.
    writeFileSync(join(fresh, 'backend.lock.pid'), `${process.pid}\n`);
    writeFileSync(join(fresh, 'protected.db'), 'do-not-delete');

    const lockRefused = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.notEqual(lockRefused.status, 0);
    assert.match(lockRefused.stderr, /refusing to wipe.*backend\.lock\.pid/);
    assert.equal(readFileSync(join(fresh, 'protected.db'), 'utf8'), 'do-not-delete', 'ui-check.sh must not wipe locked -fresh profile');

    // 3. Malformed launcher.lock must also fail closed without wiping.
    rmSync(join(fresh, 'backend.lock.pid'));
    writeFileSync(join(fresh, 'launcher.lock'), 'corrupt-lock');
    const malformedRefused = spawnSync('bash', ['scripts/ui-check.sh', 'start', '--fresh'], {
      cwd: f.worktree,
      encoding: 'utf8',
      env: f.env,
    });
    assert.notEqual(malformedRefused.status, 0);
    assert.match(malformedRefused.stderr, /refusing to wipe.*malformed launcher\.lock/);
    assert.equal(readFileSync(join(fresh, 'protected.db'), 'utf8'), 'do-not-delete');
  } finally {
    f.cleanup();
  }
});

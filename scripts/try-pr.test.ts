import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  PREVIEW_STATE_FILE,
  PREVIEW_WEB_LOCK_FILE,
  checkPreviewLocks,
  checkoutPreviewBranch,
  classifyChangedFiles,
  decideDbAction,
  deriveVitePort,
  ensurePreviewUnlocked,
  expectedPreviewProfile,
  extractDriveUrl,
  extractTaskId,
  findFreeLoopbackPort,
  mergePrCommits,
  normalizeBranchName,
  ownSettingsFor,
  parseTryPrArgs,
  readPreviewState,
  recoverPreviewWorktree,
  resolvePreviewDir,
  samePrSet,
  samePreviewTarget,
  webLockStatus,
  writePreviewState,
  writePreviewWebLock,
} from './try-pr-lib.ts';

const repoRoot = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '');

function mkTmp(prefix: string): string {
  return mkdtempSync(join(realpathSync(tmpdir()), prefix));
}

function git(cwd: string, args: string[]): string {
  return execFileSync('git', args, {
    cwd,
    encoding: 'utf8',
    env: {
      ...process.env,
      GIT_AUTHOR_NAME: 'Test Author',
      GIT_AUTHOR_EMAIL: 'test@assembly.local',
      GIT_COMMITTER_NAME: 'Test Author',
      GIT_COMMITTER_EMAIL: 'test@assembly.local',
    },
  }).trim();
}

test('dedicated Vite port derivation stays in 5280..6279, never 5180, and steps past busy ports', async () => {
  for (const offset of [0, 1, 518, 999, 1000, 4567, 8999]) {
    const port = deriveVitePort(offset);
    assert.ok(port >= 5280 && port <= 6279, `port ${port} out of range for offset ${offset}`);
    assert.notEqual(port, 5180);
  }
  const fromHome = deriveVitePort('/tmp/assembly-dev/worktrees/_preview-deadbeef01234567');
  assert.ok(fromHome >= 5280 && fromHome <= 6279);
  assert.notEqual(fromHome, 5180);

  // Explicitly passing 5180 still refuses 5180.
  const shifted = await findFreeLoopbackPort(5180);
  assert.notEqual(shifted, 5180);
  assert.ok(shifted >= 5280);

  // Occupy a loopback port and verify stepping forward to the next free port.
  const blocker = createServer();
  await new Promise<void>((resolveListen, reject) => {
    blocker.once('error', reject);
    blocker.listen({ host: '127.0.0.1', port: 0, exclusive: true }, () => resolveListen());
  });
  try {
    const addr = blocker.address();
    assert.ok(addr && typeof addr === 'object');
    const busyPort = addr.port;
    const freePort = await findFreeLoopbackPort(busyPort, 20);
    assert.notEqual(freePort, busyPort);
    assert.notEqual(freePort, 5180);
    assert.ok(freePort > busyPort && freePort < busyPort + 20);
  } finally {
    await new Promise<void>(resolveClose => blocker.close(() => resolveClose()));
  }
});

test('web lockfile SHA-256 detection triggers install on missing stamp, missing node_modules, or lockfile edit', () => {
  const dir = mkTmp('try-pr-lock-');
  try {
    mkdirSync(join(dir, 'web'), { recursive: true });
    const lockPath = join(dir, 'web', 'pnpm-lock.yaml');
    writeFileSync(lockPath, 'lockfileVersion: 9.0\npackages:\n  a: 1.0.0\n');

    // Missing node_modules -> install needed.
    const missingModules = webLockStatus(dir);
    assert.equal(missingModules.needed, true);
    assert.ok(missingModules.currentHash && missingModules.currentHash.length === 64);

    // node_modules exists, but stamp missing -> install needed.
    mkdirSync(join(dir, 'web', 'node_modules'), { recursive: true });
    const missingStamp = webLockStatus(dir);
    assert.equal(missingStamp.needed, true);
    assert.match(missingStamp.reason, /\.preview-web-lock missing/);

    // Write matching stamp -> unchanged.
    writePreviewWebLock(dir, missingStamp.currentHash!);
    const clean = webLockStatus(dir);
    assert.equal(clean.needed, false);
    assert.equal(clean.savedHash, clean.currentHash);

    // Mutate pnpm-lock.yaml -> SHA-256 changes -> install needed.
    writeFileSync(lockPath, 'lockfileVersion: 9.0\npackages:\n  a: 1.0.1\n');
    const changed = webLockStatus(dir);
    assert.equal(changed.needed, true);
    assert.notEqual(changed.currentHash, clean.currentHash);
    assert.match(changed.reason, /changed/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('changed-layer, hardContract, schema detection, and DB re-seed policy', () => {
  const webOnly = classifyChangedFiles(['web/src/routes/+page.svelte', 'README.md'], false);
  assert.deepEqual(webOnly.layers, ['web']);
  assert.deepEqual(webOnly.contractFiles, []);
  assert.deepEqual(webOnly.schemaFiles, []);

  const multi = classifyChangedFiles([
    'dotnet/Assembly.Infrastructure/Socket/Frames.cs',
    'dotnet/Assembly.Application/Features/Chat/ChatSchema.cs',
    'dotnet/Assembly.DevSeed/SeedWorld.cs',
    'desktop/src/main.rs',
    'docs/SchemaNotes.md',
  ], true);
  assert.deepEqual(multi.layers, ['dotnet', 'desktop']);
  assert.deepEqual(multi.contractFiles, [
    'dotnet/Assembly.Infrastructure/Socket/Frames.cs',
    'dotnet/Assembly.Application/Features/Chat/ChatSchema.cs',
  ]);
  assert.deepEqual(multi.schemaFiles, [
    'dotnet/Assembly.Application/Features/Chat/ChatSchema.cs',
    'dotnet/Assembly.DevSeed/SeedWorld.cs',
  ]);

  assert.equal(samePrSet([12, 5], [5, 12]), true);
  assert.equal(samePrSet([12], [12, 13]), false);
  assert.equal(samePrSet(undefined, [12]), false);

  assert.equal(decideDbAction({ fresh: true, keepDb: false, samePrSet: true, schemaChanged: false }), 'wipe-fresh');
  assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: true, schemaChanged: false }), 'keep');
  assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: false, schemaChanged: false }), 'reseed');
  assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: true, schemaChanged: true }), 'reseed');
  assert.equal(decideDbAction({ fresh: false, keepDb: false, samePrSet: true, schemaChanged: false }), 'reseed');
});

test('multi-PR merge conflict aborts cleanly, leaves _preview detached at origin/main, and preserves stamps + warm caches', () => {
  const base = mkTmp('try-pr-git-');
  const originBare = join(base, 'origin.git');
  const mainRepo = join(base, 'main');
  const previewDir = join(base, '_preview');
  try {
    mkdirSync(originBare);
    git(originBare, ['init', '--bare', '-q']);
    git(base, ['clone', '-q', originBare, mainRepo]);
    git(mainRepo, ['checkout', '-q', '-b', 'main']);
    writeFileSync(join(mainRepo, '.gitignore'), 'target/\n');
    writeFileSync(join(mainRepo, 'shared.txt'), 'line 1\n');
    writeFileSync(join(mainRepo, 'other.txt'), 'base\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'base commit']);
    git(mainRepo, ['push', '-q', '-u', 'origin', 'main']);
    const mainSha = git(mainRepo, ['rev-parse', 'HEAD']);

    // PR 10: edits shared.txt and adds pr10.txt.
    git(mainRepo, ['checkout', '-q', '-b', 'pr-10', 'main']);
    writeFileSync(join(mainRepo, 'shared.txt'), 'from pr 10\n');
    writeFileSync(join(mainRepo, 'pr10.txt'), 'hello 10\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'pr 10']);
    const pr10Sha = git(mainRepo, ['rev-parse', 'HEAD']);

    // PR 20: clean edit on other.txt.
    git(mainRepo, ['checkout', '-q', '-b', 'pr-20', 'main']);
    writeFileSync(join(mainRepo, 'other.txt'), 'from pr 20\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'pr 20']);
    const pr20Sha = git(mainRepo, ['rev-parse', 'HEAD']);

    // PR 30: conflicting edit on shared.txt.
    git(mainRepo, ['checkout', '-q', '-b', 'pr-30', 'main']);
    writeFileSync(join(mainRepo, 'shared.txt'), 'conflicting pr 30\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'pr 30']);
    const pr30Sha = git(mainRepo, ['rev-parse', 'HEAD']);

    git(mainRepo, ['checkout', '-q', 'main']);
    git(mainRepo, ['worktree', 'add', '-q', '--detach', previewDir, 'origin/main']);

    // Place preview state, lock stamp, gitignored warm build artifact, and untracked junk.
    writeFileSync(join(previewDir, PREVIEW_STATE_FILE), '{"prs":[10]}\n');
    writeFileSync(join(previewDir, PREVIEW_WEB_LOCK_FILE), 'abc123\n');
    mkdirSync(join(previewDir, 'target'), { recursive: true });
    writeFileSync(join(previewDir, 'target', 'warm.bin'), 'keep-me');
    writeFileSync(join(previewDir, 'stale-junk.txt'), 'remove-me');

    // 1. Clean multi-PR merge succeeds and preserves preview files + warm cache while cleaning junk.
    const okMerge = mergePrCommits(previewDir, [{ pr: 10, sha: pr10Sha }, { pr: 20, sha: pr20Sha }], 'origin/main');
    assert.equal(okMerge.ok, true);
    assert.equal(readFileSync(join(previewDir, 'shared.txt'), 'utf8'), 'from pr 10\n');
    assert.equal(readFileSync(join(previewDir, 'other.txt'), 'utf8'), 'from pr 20\n');
    assert.equal(existsSync(join(previewDir, 'stale-junk.txt')), false);
    assert.equal(existsSync(join(previewDir, PREVIEW_STATE_FILE)), true);
    assert.equal(existsSync(join(previewDir, PREVIEW_WEB_LOCK_FILE)), true);
    assert.equal(readFileSync(join(previewDir, 'target', 'warm.bin'), 'utf8'), 'keep-me');

    // 2. Conflicting multi-PR merge aborts cleanly, reports PR #30 and shared.txt, and detaches at origin/main.
    const conflict = mergePrCommits(previewDir, [{ pr: 10, sha: pr10Sha }, { pr: 30, sha: pr30Sha }], 'origin/main');
    assert.equal(conflict.ok, false);
    assert.equal(conflict.pr, 30);
    assert.deepEqual(conflict.conflicts, ['shared.txt']);
    assert.equal(git(previewDir, ['rev-parse', 'HEAD']), mainSha);
    assert.equal(git(previewDir, ['branch', '--show-current']), '');
    assert.notEqual(spawnSync('git', ['-C', previewDir, 'rev-parse', '--verify', '-q', 'MERGE_HEAD']).status, 0);
    assert.equal(readFileSync(join(previewDir, 'shared.txt'), 'utf8'), 'line 1\n');
    assert.equal(existsSync(join(previewDir, PREVIEW_STATE_FILE)), true);
    assert.equal(existsSync(join(previewDir, PREVIEW_WEB_LOCK_FILE)), true);
    assert.equal(readFileSync(join(previewDir, 'target', 'warm.bin'), 'utf8'), 'keep-me');

    // 3. Recovery from a manually interrupted merge cleans MERGE_HEAD without git reset --hard.
    mergePrCommits(previewDir, [{ pr: 10, sha: pr10Sha }], 'origin/main');
    const interrupted = spawnSync(
      'git',
      ['-C', previewDir, '-c', 'user.name=Test Author', '-c', 'user.email=test@assembly.local', 'merge', '--no-edit', '--no-ff', pr30Sha],
      { encoding: 'utf8' },
    );
    assert.notEqual(interrupted.status, 0);
    assert.equal(spawnSync('git', ['-C', previewDir, 'rev-parse', '--verify', '-q', 'MERGE_HEAD']).status, 0);
    recoverPreviewWorktree(previewDir, 'origin/main');
    assert.notEqual(spawnSync('git', ['-C', previewDir, 'rev-parse', '--verify', '-q', 'MERGE_HEAD']).status, 0);
    assert.equal(git(previewDir, ['rev-parse', 'HEAD']), mainSha);
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

test('isolated profile path never touches ~/assembly-dotnet or macOS Application Support, and lock checks fail closed', () => {
  const base = mkTmp('try-pr-iso-');
  const fakeHome = join(base, 'home');
  const fakePreview = join(base, 'worktrees', '_preview');
  try {
    mkdirSync(fakeHome, { recursive: true });
    mkdirSync(join(fakePreview, 'desktop'), { recursive: true });
    mkdirSync(join(fakePreview, 'dotnet', 'Assembly.Desktop'), { recursive: true });
    writeFileSync(join(fakePreview, 'desktop', 'Cargo.toml'), '[package]\nname = "assembly-desktop"\n');
    writeFileSync(join(fakePreview, 'dotnet', 'Assembly.Desktop', 'Assembly.Desktop.csproj'), '<Project/>\n');

    // Path resolution precedence.
    assert.equal(
      resolvePreviewDir({ env: { ASSEMBLY_WORKTREES_DIR: join(base, 'custom') }, platform: 'darwin', userHome: fakeHome, hasVolumesFiles: true }),
      join(base, 'custom', '_preview'),
    );
    assert.equal(
      resolvePreviewDir({ env: {}, platform: 'darwin', userHome: fakeHome, hasVolumesFiles: true }),
      '/Volumes/Files/assembly-worktrees/_preview',
    );
    assert.equal(
      resolvePreviewDir({ env: {}, platform: 'darwin', userHome: fakeHome, hasVolumesFiles: false }),
      join(fakeHome, 'dev', 'work', 'worktrees', 'Assembly', '_preview'),
    );
    assert.equal(
      resolvePreviewDir({ env: {}, platform: 'linux', userHome: fakeHome, hasVolumesFiles: true }),
      join(fakeHome, 'dev', 'work', 'worktrees', 'Assembly', '_preview'),
    );

    // Profile isolation: must sit under <home>/assembly-dev/worktrees/-preview-<16hex> (seed-dev sanitizes _ -> -).
    const settings = ownSettingsFor(fakePreview, fakeHome);
    assert.equal(settings.home, expectedPreviewProfile(fakePreview, fakeHome));
    assert.match(settings.home, new RegExp(`^${fakeHome.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}/assembly-dev/worktrees/-preview-[0-9a-f]{16}$`));
    assert.equal(settings.home.includes('assembly-dotnet'), false);
    assert.equal(settings.home.includes('Application Support'), false);
    assert.ok(settings.port >= 20000 && settings.port < 29000);
    assert.equal(existsSync(join(fakePreview, '.lane')), false);

    // Lock checks fail closed on active backend.lock.pid, launcher.lock, app-dev-owner.json, or malformed files.
    mkdirSync(settings.home, { recursive: true });
    assert.deepEqual(checkPreviewLocks(settings.home), []);
    assert.doesNotThrow(() => ensurePreviewUnlocked(settings.home));

    writeFileSync(join(settings.home, 'backend.lock.pid'), `${process.pid}\n`);
    assert.throws(() => ensurePreviewUnlocked(settings.home), /backend\.lock\.pid/);
    rmSync(join(settings.home, 'backend.lock.pid'));

    writeFileSync(join(settings.home, 'launcher.lock'), JSON.stringify({ launcher: process.pid }));
    assert.throws(() => ensurePreviewUnlocked(settings.home), /launcher\.lock/);
    writeFileSync(join(settings.home, 'launcher.lock'), '{bad json');
    assert.throws(() => ensurePreviewUnlocked(settings.home), /malformed launcher\.lock/);
    rmSync(join(settings.home, 'launcher.lock'));

    const selfIdentity = execFileSync('ps', ['-p', String(process.pid), '-o', 'lstart=', '-o', 'command='], { encoding: 'utf8' }).trim();
    writeFileSync(join(settings.home, 'app-dev-owner.json'), JSON.stringify({ pid: process.pid, home: settings.home, identity: selfIdentity }));
    assert.throws(() => ensurePreviewUnlocked(settings.home), /app-dev-owner\.json/);

    // Reused PID with mismatched identity is treated as stale, not blocking.
    writeFileSync(join(settings.home, 'app-dev-owner.json'), JSON.stringify({ pid: process.pid, home: settings.home, identity: 'stale-different-process' }));
    assert.deepEqual(checkPreviewLocks(settings.home), []);
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

test('CLI arg parsing, task ID extraction, and Drive URL extraction', () => {
  assert.deepEqual(parseTryPrArgs(['42', '#7', '42', '--release', '--dry-run']), {
    kind: 'prs', prs: [42, 7], release: true, fresh: false, keepDb: false, dryRun: true,
  });
  assert.deepEqual(parseTryPrArgs(['--ready', '--fresh']), {
    kind: 'ready', release: false, fresh: true, keepDb: false, dryRun: false,
  });
  assert.deepEqual(parseTryPrArgs(['pull']), {
    kind: 'pull', release: undefined, fresh: false, keepDb: true, dryRun: false,
  });
  assert.deepEqual(parseTryPrArgs(['--adopt', 'tsk-1761-unified']), {
    kind: 'adopt', lane: 'tsk-1761-unified', dryRun: false,
  });
  assert.deepEqual(parseTryPrArgs(['note', '123', 'Looks good', '--shot', '/tmp/a.png']), {
    kind: 'note', pr: 123, feedback: 'Looks good', shot: '/tmp/a.png',
  });
  assert.throws(() => parseTryPrArgs(['42', '--fresh', '--keep-db']), /Cannot combine/);
  assert.throws(() => parseTryPrArgs(['--adopt', 'main']), /Invalid lane name/);
  assert.deepEqual(parseTryPrArgs(['--branch', 'origin/jesse-test', '--fresh', '--dry-run']), {
    kind: 'branch', branch: 'jesse-test', release: false, fresh: true, keepDb: false, dryRun: true,
  });
  assert.deepEqual(parseTryPrArgs(['--branch=preview/wave-1', '--release']), {
    kind: 'branch', branch: 'preview/wave-1', release: true, fresh: false, keepDb: false, dryRun: false,
  });
  assert.equal(normalizeBranchName('refs/heads/jesse-test'), 'jesse-test');
  assert.throws(() => parseTryPrArgs(['--branch', 'jesse-test', '241']), /Cannot combine --branch/);
  assert.throws(() => parseTryPrArgs(['--branch', 'jesse-test', '--ready']), /Cannot combine --branch/);
  assert.throws(() => parseTryPrArgs(['--branch', '../bad']), /Invalid branch name/);
  assert.throws(() => parseTryPrArgs(['--branch', '-flag']), /Invalid branch name/);
  assert.throws(() => parseTryPrArgs(['--branch', 'a b']), /Invalid branch name/);

  assert.equal(extractTaskId('feat: TSK-1761 unified loop', 'lane/other'), 'TSK-1761');
  assert.equal(extractTaskId('Unified loop', 'lane/tsk-1761-unified-workflow'), 'TSK-1761');
  assert.equal(extractTaskId('Chore update', 'chore/no-task'), null);
  assert.equal(
    extractDriveUrl('copied into /tmp/x.png\nPR #1 review note — https://drive.google.com/uc?export=view&id=FILE123\nhttps://drive.google.com/drive/folders/DIR456\n'),
    'https://drive.google.com/uc?export=view&id=FILE123',
  );
});

test('bench.sh --peek fails fast without screen-relay and down() sends SIGINT to clip-state.json before stopping Xvfb', async () => {
  const base = mkTmp('bench-peek-clip-');
  const home = join(base, 'home');
  const worktree = join(base, 'worktree');
  const bin = join(base, 'bin');
  const orderLog = join(base, 'order.log');
  try {
    mkdirSync(home, { recursive: true });
    mkdirSync(join(worktree, 'scripts'), { recursive: true });
    mkdirSync(join(worktree, 'dotnet', 'scripts'), { recursive: true });
    mkdirSync(bin, { recursive: true });

    writeFileSync(join(worktree, 'scripts', 'lane-env.sh'), readFileSync(join(repoRoot, 'scripts/lane-env.sh')));
    writeFileSync(join(worktree, 'scripts', 'bench.sh'), readFileSync(join(repoRoot, 'scripts/bench.sh')));
    chmodSync(join(worktree, 'scripts', 'bench.sh'), 0o755);
    writeFileSync(join(worktree, '.lane'), 'LANE_NAME=peektest\nLANE_NUMBER=4\n');
    git(worktree, ['init', '-q', '-b', 'lane/peektest']);

    // 1. --peek must fail fast BEFORE builds or Xvfb when screen-relay is absent.
    const env: NodeJS.ProcessEnv = { ...process.env, HOME: home, PATH: `${bin}:/usr/bin:/bin`, ORDER_LOG: orderLog };
    const missingPeek = spawnSync('bash', ['scripts/bench.sh', 'up', '--peek'], { cwd: worktree, encoding: 'utf8', env });
    assert.equal(missingPeek.status, 1);
    assert.match(missingPeek.stderr, /npm install -g screen-relay && screen-relay install --backend x11 --yes/);
    assert.equal(existsSync(join(home, 'assembly-dotnet-peektest', 'bench', 'pids')), false, 'must fail before creating bench/pids');

    // 2. bench.sh down stops peek right after openbox and sends SIGINT to clip-state.json BEFORE ui-check.sh stop (Xvfb).
    const data = join(home, 'assembly-dotnet-peektest');
    const benchDir = join(data, 'bench');
    mkdirSync(join(data, 'ui-check'), { recursive: true });
    mkdirSync(benchDir, { recursive: true });

    writeFileSync(
      join(worktree, 'scripts', 'ui-check.sh'),
      `#!/usr/bin/env bash\nprintf 'ui-check-stop\\n' >> "$ORDER_LOG"\nrm -f "${join(data, 'ui-check', 'state')}"\n`,
      { mode: 0o755 },
    );
    writeFileSync(
      join(worktree, 'dotnet', 'scripts', 'workbox.sh'),
      '#!/usr/bin/env bash\necho "not loaded" >&2\nexit 1\n',
      { mode: 0o755 },
    );
    writeFileSync(join(data, 'ui-check', 'state'), 'xvfb=999999\n');

    // Spawn a fake ffmpeg process that records SIGINT reception and exits cleanly.
    const fakeClip = spawn(
      process.execPath,
      ['-e', `const fs=require('node:fs');process.on('SIGINT',()=>{fs.appendFileSync(process.env.ORDER_LOG,'clip-sigint\\n');process.exit(0);});console.log('ready');setInterval(()=>{},1000);`],
      { env, stdio: ['ignore', 'pipe', 'ignore'] },
    );
    const fakePeek = spawn(
      process.execPath,
      ['-e', `const fs=require('node:fs');process.on('SIGTERM',()=>{fs.appendFileSync(process.env.ORDER_LOG,'peek-sigterm\\n');process.exit(0);});console.log('ready');setInterval(()=>{},1000);`],
      { env, stdio: ['ignore', 'pipe', 'ignore'] },
    );
    try {
      await Promise.all([
        new Promise<void>(r => fakeClip.stdout!.once('data', () => r())),
        new Promise<void>(r => fakePeek.stdout!.once('data', () => r())),
      ]);
      writeFileSync(join(benchDir, 'pids'), `peek=${fakePeek.pid}\n`);
      writeFileSync(
        join(benchDir, 'clip-state.json'),
        JSON.stringify({ pid: fakeClip.pid, t0Ms: Date.now(), rawPath: '/tmp/raw.mp4', stepsPath: '/tmp/steps.json', display: ':99' }),
      );

      const downRes = await new Promise<{ status: number | null; stderr: string }>((resolveDown, rejectDown) => {
        const child = spawn('bash', ['scripts/bench.sh', 'down'], { cwd: worktree, env, stdio: ['ignore', 'pipe', 'pipe'] });
        let stderr = '';
        child.stderr!.on('data', chunk => { stderr += String(chunk); });
        child.once('error', rejectDown);
        child.once('close', status => resolveDown({ status, stderr }));
      });
      assert.equal(downRes.status, 0, downRes.stderr);
      assert.equal(existsSync(join(benchDir, 'clip-state.json')), false, 'clip-state.json must be removed by down()');
      assert.equal(existsSync(join(benchDir, 'pids')), false, 'pids must be removed by down()');
      const events = readFileSync(orderLog, 'utf8').trim().split('\n');
      assert.deepEqual(events, ['peek-sigterm', 'clip-sigint', 'ui-check-stop']);
    } finally {
      if (fakeClip.exitCode === null) fakeClip.kill('SIGKILL');
      if (fakePeek.exitCode === null) fakePeek.kill('SIGKILL');
    }
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

test('--branch preview detaches cleanly at branch ref, preserves warm caches/stamps, and triggers DB re-seed on target switch', () => {
  const base = mkTmp('try-pr-branch-');
  const originBare = join(base, 'origin.git');
  const mainRepo = join(base, 'main');
  const previewDir = join(base, '_preview');
  try {
    mkdirSync(originBare);
    git(originBare, ['init', '--bare', '-q']);
    git(base, ['clone', '-q', originBare, mainRepo]);
    git(mainRepo, ['checkout', '-q', '-b', 'main']);
    writeFileSync(join(mainRepo, '.gitignore'), 'target/\n');
    writeFileSync(join(mainRepo, 'app.txt'), 'main\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'base']);
    git(mainRepo, ['push', '-q', '-u', 'origin', 'main']);

    git(mainRepo, ['checkout', '-q', '-b', 'jesse-test', 'main']);
    writeFileSync(join(mainRepo, 'app.txt'), 'combined preview\n');
    git(mainRepo, ['add', '.']);
    git(mainRepo, ['commit', '-q', '-m', 'combined preview']);
    const branchSha = git(mainRepo, ['rev-parse', 'HEAD']);
    git(mainRepo, ['push', '-q', '-u', 'origin', 'jesse-test']);

    git(mainRepo, ['checkout', '-q', 'main']);
    git(mainRepo, ['worktree', 'add', '-q', '--detach', previewDir, 'origin/main']);
    mkdirSync(join(previewDir, 'target'), { recursive: true });
    writeFileSync(join(previewDir, 'target', 'warm.bin'), 'keep-me');
    writeFileSync(join(previewDir, PREVIEW_WEB_LOCK_FILE), 'lock-hash\n');
    writeFileSync(join(previewDir, 'junk.txt'), 'delete-me');

    checkoutPreviewBranch(previewDir, branchSha);
    assert.equal(git(previewDir, ['rev-parse', 'HEAD']), branchSha);
    assert.equal(git(previewDir, ['branch', '--show-current']), '');
    assert.equal(readFileSync(join(previewDir, 'app.txt'), 'utf8'), 'combined preview\n');
    assert.equal(existsSync(join(previewDir, 'junk.txt')), false);
    assert.equal(existsSync(join(previewDir, PREVIEW_WEB_LOCK_FILE)), true);
    assert.equal(readFileSync(join(previewDir, 'target', 'warm.bin'), 'utf8'), 'keep-me');

    writePreviewState(previewDir, { prs: [], headShas: {}, branch: 'jesse-test', branchSha, release: false });
    const loaded = readPreviewState(previewDir);
    assert.deepEqual(loaded, { prs: [], headShas: {}, branch: 'jesse-test', branchSha, release: false });

    assert.equal(samePreviewTarget(loaded, { branch: 'jesse-test' }), true);
    assert.equal(samePreviewTarget(loaded, { branch: 'other-wave' }), false);
    assert.equal(samePreviewTarget(loaded, { prs: [241] }), false);
    assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: samePreviewTarget(loaded, { branch: 'jesse-test' }), schemaChanged: false }), 'keep');
    assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: samePreviewTarget(loaded, { prs: [241] }), schemaChanged: false }), 'reseed');
    assert.equal(decideDbAction({ fresh: false, keepDb: true, samePrSet: samePreviewTarget(loaded, { branch: 'other-wave' }), schemaChanged: false }), 'reseed');
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

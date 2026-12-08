import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { agentsNeedInstall, ensureEmptyAgentsIfUnseeded, seedMarker } from './seed-dev.ts';
import {
  FRESH_PROFILE_DIR_NAME, PREVIEW_STATE_FILE, assertCheckoutSupportsWorktreeProfile,
  assertPreviewProfilePath, assertTargetSupportsWorktreeProfile, buildReleaseLaunchEnv, checkPreviewLocks,
  checkoutPreviewBranch, classifyChangedFiles, decideDbAction, deriveVitePort, ensurePreviewUnlocked,
  ensureProfileGitExclude, extractDriveUrl, extractTaskId, findEvidenceBinary, findExecutableOnPath,
  findFreeLoopbackPort, hasPrPreviewSchemaChange, hasSchemaChangeBetween, isProfileSeeded,
  mergePrCommits, ownSettingsFor, parseTryPrArgs, readPreviewState, recoverPreviewWorktree,
  resolveMainRepo, resolvePreviewDir, resolveWorktreesBase, webLockStatus, writePreviewState,
  writePreviewWebLock, type OwnSettings,
} from './try-pr-lib.ts';

const USAGE = `Usage:
  pnpm try-pr <pr1> [pr2 ...] [--release] [--seed] [--fresh] [--keep-db] [--dry-run]
  pnpm try-pr --branch <name> [--release] [--seed] [--fresh] [--keep-db] [--dry-run]
  pnpm try-pr --ready [--release] [--seed] [--fresh] [--keep-db] [--dry-run]
  pnpm try-pr pull [--release] [--debug] [--seed] [--fresh] [--keep-db] [--dry-run]
  pnpm try-pr --adopt <lane> [--dry-run]
  pnpm try-pr note <pr-num> "<feedback>" [--shot <png>]
  pnpm try-pr status
  pnpm try-pr clean`;

const lifecycle = new AbortController();
const onSignal = () => lifecycle.abort();

async function spawnOwned(
  command: string,
  args: string[],
  options: { cwd?: string; env?: NodeJS.ProcessEnv; capture?: boolean } = {},
): Promise<{ status: number; stdout: string; stderr: string }> {
  lifecycle.signal.throwIfAborted();
  const capture = Boolean(options.capture);
  const child = spawn(command, args, {
    cwd: options.cwd,
    env: options.env ?? process.env,
    stdio: ['inherit', capture ? 'pipe' : 'inherit', capture ? 'pipe' : 'inherit'],
    detached: true,
  });
  let stdout = '';
  let stderr = '';
  child.stdout?.on('data', bytes => { stdout += String(bytes); });
  child.stderr?.on('data', bytes => { stderr += String(bytes); });
  const stop = () => {
    if (!child.pid) return;
    try { process.kill(-child.pid, 'SIGTERM'); } catch { try { child.kill('SIGTERM'); } catch {} }
  };
  lifecycle.signal.addEventListener('abort', stop, { once: true });
  if (lifecycle.signal.aborted) stop();
  try {
    const status = await new Promise<number>((resolveCode, reject) => {
      child.once('error', reject);
      child.once('close', code => resolveCode(code ?? 1));
    });
    lifecycle.signal.throwIfAborted();
    return { status, stdout, stderr };
  } finally {
    lifecycle.signal.removeEventListener('abort', stop);
  }
}

async function runChecked(
  command: string,
  args: string[],
  options: { cwd?: string; env?: NodeJS.ProcessEnv; capture?: boolean } = {},
): Promise<string> {
  const result = await spawnOwned(command, args, options);
  if (result.status !== 0) {
    const detail = (result.stderr || result.stdout).trim();
    throw Object.assign(
      new Error(`${command} ${args[0] ?? ''} failed (${result.status})${detail ? `: ${detail}` : ''}`),
      { exitCode: result.status },
    );
  }
  return result.stdout.trim();
}

async function ensurePreviewWorktree(mainRepo: string, previewDir: string): Promise<void> {
  ensureProfileGitExclude(mainRepo);
  if (existsSync(previewDir)) {
    if (existsSync(join(previewDir, '.lane'))) {
      throw new Error(`Refusing to use ${previewDir}: found unexpected .lane file (preview must stay lane-free).`);
    }
    if (!existsSync(join(previewDir, '.git'))) {
      throw new Error(`${previewDir} exists but is not a git worktree; remove it manually and retry.`);
    }
    return;
  }
  mkdirSync(dirname(previewDir), { recursive: true });
  await spawnOwned('git', ['-C', mainRepo, 'worktree', 'prune'], { capture: true });
  await runChecked('git', ['-C', mainRepo, 'worktree', 'add', '--detach', previewDir, 'origin/main']);
  if (existsSync(join(previewDir, '.lane'))) {
    throw new Error(`Unexpected .lane file present in new preview worktree ${previewDir}.`);
  }
}

async function ensureWebDependencies(previewDir: string): Promise<void> {
  const status = webLockStatus(previewDir);
  if (!status.needed || !status.currentHash) return;
  console.log(`try-pr: installing web dependencies (${status.reason})`);
  await runChecked('pnpm', ['--dir', 'web', 'install', '--frozen-lockfile'], { cwd: previewDir });
  writePreviewWebLock(previewDir, status.currentHash);
}

async function ensureAdaptersForRelease(previewDir: string, settings: OwnSettings, baseEnv: NodeJS.ProcessEnv): Promise<void> {
  const agentsFile = join(settings.home, 'agents.json');
  if (!agentsNeedInstall(agentsFile, ensureEmptyAgentsIfUnseeded(settings.home))) return;
  const installEnv: NodeJS.ProcessEnv = { ...baseEnv };
  if (existsSync(agentsFile)) installEnv.ASSEMBLY_REPAIR_ONLY = '1';
  const installerArgs = ['dotnet/scripts/agents-file.sh', process.env.ADAPTERS ?? settings.adapters, agentsFile];
  const installed = await spawnOwned('bash', installerArgs, { cwd: previewDir, env: installEnv });
  if (installed.status === 0) return;

  console.warn('try-pr: no compatible published adapter release; building local adapter bundle');
  const packager = join(previewDir, 'scripts', 'package-adapters.ts');
  const output = join(previewDir, 'desktop', 'target', 'local-adapters');
  const versions = await spawnOwned(process.execPath, [packager, 'resolve'], { cwd: previewDir, env: baseEnv, capture: true });
  if (versions.status === 0 && versions.stdout.trim()) {
    const built = await spawnOwned(
      process.execPath,
      [packager, 'build-local', `${process.platform}-${process.arch}`, versions.stdout.trim(), output],
      { cwd: previewDir, env: baseEnv },
    );
    if (built.status === 0) {
      const retried = await spawnOwned('bash', [...installerArgs, output], { cwd: previewDir, env: installEnv });
      if (retried.status === 0) return;
    }
  }
  console.warn('try-pr: adapters could not be updated; launching with existing agents.json if present');
}

export async function launchRelease(previewDir: string, settings: OwnSettings, deps: {
  baseEnv?: NodeJS.ProcessEnv; run?: typeof runChecked; spawn?: typeof spawnOwned; ensureAdapters?: typeof ensureAdaptersForRelease;
} = {}): Promise<number> {
  const buildEnv: NodeJS.ProcessEnv = { ...(deps.baseEnv ?? process.env), DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_NOLOGO: '1', MSBUILDDISABLENODEREUSE: '1' };
  const [run, runSpawn, prepareAdapters] = [deps.run ?? runChecked, deps.spawn ?? spawnOwned, deps.ensureAdapters ?? ensureAdaptersForRelease];
  const backendDir = join(previewDir, 'desktop', 'target', 'release-backend');
  console.log('try-pr: building release web bundle (pnpm --dir web build)');
  await run('pnpm', ['--dir', 'web', 'build'], { cwd: previewDir, env: buildEnv });
  console.log('try-pr: building release desktop binary (cargo build --release --locked)');
  await run('cargo', ['build', '--release', '--locked', '--manifest-path', 'desktop/Cargo.toml'], { cwd: previewDir, env: buildEnv });
  console.log('try-pr: publishing release backend (dotnet publish -c Release)');
  await run('dotnet', ['publish', '-c', 'Release', '-o', 'desktop/target/release-backend', 'dotnet/Assembly.Desktop'], { cwd: previewDir, env: buildEnv });
  mkdirSync(backendDir, { recursive: true });
  const laneFile = join(backendDir, 'lane.json'), tempLane = `${laneFile}.${process.pid}.tmp`;
  writeFileSync(tempLane, `${JSON.stringify({ port: settings.port, home: settings.home, tokenFile: settings.tokenFile, remotePort: settings.remotePort, remoteTokenFile: settings.remoteTokenFile }, null, 2)}\n`);
  renameSync(tempLane, laneFile);
  mkdirSync(settings.home, { recursive: true });
  await prepareAdapters(previewDir, settings, buildEnv);
  const launchEnv = buildReleaseLaunchEnv(previewDir, backendDir, buildEnv);
  const executable = join(previewDir, 'desktop', 'target', 'release', 'assembly-desktop');
  console.log(`try-pr: launching release binary (${executable})\n  profile: ${settings.home}\n  backend: 127.0.0.1:${settings.port}\n  remote:  prefers signed GitHub release; falls back to local build/push if not published`);
  return (await runSpawn(executable, [], { cwd: previewDir, env: launchEnv })).status;
}

async function launchDebugHybrid(worktreeDir: string, settings: OwnSettings): Promise<number> {
  const basePort = deriveVitePort(settings.offset);
  const vitePort = await findFreeLoopbackPort(basePort);
  const hybridUrl = `http://127.0.0.1:${vitePort}/`;
  const launchEnv: NodeJS.ProcessEnv = {
    ...process.env,
    ASSEMBLY_HYBRID_URL: hybridUrl,
  };
  delete launchEnv.ASSEMBLY_WEBVIEW_URL;

  console.log(`try-pr: launching hybrid:dev in ${worktreeDir}`);
  console.log(`  profile: ${settings.home}`);
  console.log(`  backend: 127.0.0.1:${settings.port}`);
  console.log(`  vite:    ${hybridUrl}`);
  const result = await spawnOwned(process.execPath, [join(worktreeDir, 'scripts', 'hybrid-dev.ts')], {
    cwd: worktreeDir,
    env: launchEnv,
  });
  return result.status;
}

function writeUnseededMarker(home: string): void {
  mkdirSync(home, { recursive: true, mode: 0o700 });
  writeFileSync(seedMarker(home), `${JSON.stringify({ seeded: false })}\n`, 'utf8');
  if (!existsSync(join(home, 'agents.json'))) writeFileSync(join(home, 'agents.json'), '[]\n', 'utf8');
}

async function runPreview(options: {
  mainRepo: string; previewDir: string; prs?: number[]; branch?: string;
  release: boolean; seed: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean; isPull?: boolean;
}): Promise<number> {
  const { mainRepo, previewDir, prs = [], branch, release, seed, fresh, keepDb, dryRun, isPull = false } = options;
  const previousState = existsSync(previewDir) ? readPreviewState(previewDir) : null;
  const predicted = ownSettingsFor(previewDir);

  if (dryRun) {
    const locks = checkPreviewLocks(predicted.home);
    const vitePort = deriveVitePort(predicted.offset);
    const dbMode = fresh
      ? 'wipe-fresh (empty)'
      : seed
        ? 'seed (synthetic dev data)'
        : isProfileSeeded(predicted.home) && !keepDb
          ? 'keep (re-seed only if schema/seed files changed since previous SHA)'
          : 'keep (real unseeded profile; pass --seed for synthetic data)';
    console.log([
      'try-pr dry-run:',
      branch ? `  Branch:   origin/${branch}` : `  PRs:      ${prs.map(n => `#${n}`).join(', ')}`,
      `  mode:     ${release ? 'release (embedded web/build)' : 'debug (hybrid Vite HMR)'}`,
      `  worktree: ${previewDir}${existsSync(previewDir) ? '' : ' (will create)'}`,
      `  profile:  ${predicted.home}`,
      `  ports:    backend=${predicted.port}, vite=${vitePort}`,
      `  locks:    ${locks.length === 0 ? 'unlocked' : `BLOCKED (${locks.join('; ')})`}`,
      `  db plan:  ${dbMode}`,
    ].join('\n'));
    return 0;
  }

  if (existsSync(previewDir)) {
    if (existsSync(join(previewDir, '.lane'))) {
      throw new Error(`Refusing to mutate ${previewDir}: unexpected .lane file found.`);
    }
    ensurePreviewUnlocked(predicted.home);
  }

  let incrementalSchemaChanged = false;
  const headShas: Record<number, string> = {};
  let branchSha: string | undefined;
  let mainSha: string | undefined;

  if (branch) {
    console.log(`try-pr: fetching origin/main and origin/${branch}`);
    await runChecked('git', ['-C', mainRepo, 'fetch', 'origin', 'main']);
    await runChecked('git', ['-C', mainRepo, 'fetch', 'origin', `+refs/heads/${branch}:refs/remotes/origin/${branch}`]);
    branchSha = await runChecked('git', ['-C', mainRepo, 'rev-parse', `origin/${branch}`], { capture: true });
    assertTargetSupportsWorktreeProfile(mainRepo, branchSha, `origin/${branch}`);
    if (previousState?.branch === branch && previousState.branchSha) {
      const prev = previousState.branchSha;
      if (isPull) {
        console.log(`  origin/${branch}: ${prev === branchSha ? `unchanged (${branchSha.slice(0, 7)})` : `${prev.slice(0, 7)} -> ${branchSha.slice(0, 7)}`}`);
      }
      if (hasSchemaChangeBetween(mainRepo, prev, branchSha)) incrementalSchemaChanged = true;
    }
  } else {
    console.log(`try-pr: fetching origin/main and ${prs.map(n => `PR #${n}`).join(', ')}`);
    await runChecked('git', ['-C', mainRepo, 'fetch', 'origin', 'main']);
    mainSha = await runChecked('git', ['-C', mainRepo, 'rev-parse', 'origin/main'], { capture: true });
    assertTargetSupportsWorktreeProfile(mainRepo, mainSha, 'origin/main');
    if (isPull && previousState?.baseSha) {
      const prev = previousState.baseSha;
      console.log(`  origin/main: ${prev === mainSha ? `unchanged (${mainSha.slice(0, 7)})` : `${prev.slice(0, 7)} -> ${mainSha.slice(0, 7)}`}`);
    }
    const entries: Array<{ pr: number; sha: string }> = [];
    for (const pr of prs) {
      await runChecked('git', ['-C', mainRepo, 'fetch', 'origin', `refs/pull/${pr}/head`]);
      const sha = await runChecked('git', ['-C', mainRepo, 'rev-parse', 'FETCH_HEAD'], { capture: true });
      headShas[pr] = sha;
      entries.push({ pr, sha });
      if (isPull && previousState?.headShas[pr]) {
        const prev = previousState.headShas[pr];
        console.log(`  PR #${pr}: ${prev === sha ? `unchanged (${sha.slice(0, 7)})` : `${prev.slice(0, 7)} -> ${sha.slice(0, 7)}`}`);
      }
    }
    incrementalSchemaChanged = hasPrPreviewSchemaChange(mainRepo, previousState, prs, mainSha, headShas);
    await ensurePreviewWorktree(mainRepo, previewDir);
    ensurePreviewUnlocked(ownSettingsFor(previewDir).home);
    const merged = mergePrCommits(previewDir, entries, 'origin/main');
    if (!merged.ok) {
      console.error(`try-pr: merge conflict while merging PR #${merged.pr} onto origin/main.`);
      if (merged.conflicts.length > 0) {
        console.error('Conflicting files:');
        for (const file of merged.conflicts) console.error(`  - ${file}`);
      } else if (merged.detail) {
        console.error(merged.detail);
      }
      console.error('try-pr: aborted merge cleanly and left _preview detached at origin/main.');
      return 1;
    }
    try {
      assertCheckoutSupportsWorktreeProfile(previewDir, prs.map(n => `PR #${n}`).join(', '));
    } catch (error) {
      recoverPreviewWorktree(previewDir, 'origin/main');
      throw error;
    }
  }

  if (branch && branchSha) {
    await ensurePreviewWorktree(mainRepo, previewDir);
    ensurePreviewUnlocked(ownSettingsFor(previewDir).home);
    checkoutPreviewBranch(previewDir, branchSha);
  }
  const settings = ownSettingsFor(previewDir);

  const diffOut = await runChecked('git', ['-C', previewDir, 'diff', '--name-only', 'origin/main...HEAD'], { capture: true });
  const changedFiles = diffOut ? diffOut.split('\n').filter(Boolean) : [];
  const summary = classifyChangedFiles(changedFiles, release);
  const layerLabel = summary.layers.length > 0 ? summary.layers.join(', ') : 'none (scripts/docs only)';
  console.log(`try-pr: Changed Layers: ${layerLabel} (estimated warm rebuild: ${summary.estimate})`);
  if (summary.contractFiles.length > 0) {
    console.warn('');
    console.warn('========================================================================');
    console.warn('WARNING: Remote hardContract files changed in this preview:');
    for (const file of summary.contractFiles) console.warn(`  - ${file}`);
    console.warn('If testing live remote workbox-test compatibility, use:');
    console.warn('  pnpm try-pr --adopt <lane>');
    console.warn('========================================================================');
    console.warn('');
  }

  writePreviewState(previewDir, branch ? { prs: [], headShas: {}, branch, branchSha, release } : { prs, headShas, baseSha: mainSha, release });
  await ensureWebDependencies(previewDir);

  const dbAction = decideDbAction({
    seed,
    fresh,
    keepDb,
    profileSeeded: isProfileSeeded(settings.home),
    schemaChanged: incrementalSchemaChanged,
  });
  if (dbAction === 'wipe-fresh') {
    ensurePreviewUnlocked(settings.home);
    assertPreviewProfilePath(settings.home, previewDir);
    rmSync(settings.home, { recursive: true, force: true });
    writeUnseededMarker(settings.home);
    console.log(`try-pr: wiped isolated profile (--fresh); starting empty at ${settings.home}`);
  } else if (dbAction === 'reseed') {
    const reason = seed ? 'explicit --seed' : 'seeded profile schema/seed files changed';
    console.log(`try-pr: seeding isolated DB (${reason})`);
    await runChecked(
      process.execPath,
      [join(previewDir, 'scripts', 'seed-dev.ts'), '--worktree', previewDir, '--profile', settings.home],
      { cwd: previewDir },
    );
  } else if (!existsSync(settings.home)) {
    assertPreviewProfilePath(settings.home, previewDir);
    writeUnseededMarker(settings.home);
    console.log(`try-pr: initialized empty isolated profile at ${settings.home} (use --seed for synthetic data)`);
  } else {
    if (!existsSync(seedMarker(settings.home))) writeUnseededMarker(settings.home);
    console.log(`try-pr: keeping existing isolated profile at ${settings.home}`);
  }

  return release ? launchRelease(previewDir, settings) : launchDebugHybrid(previewDir, settings);
}

async function runReady(mainRepo: string, previewDir: string, opts: {
  release: boolean; seed: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean;
}): Promise<number> {
  const raw = await runChecked('gh', ['pr', 'list', '--author', 'jcoble-agents', '--state', 'open', '--json', 'number,isDraft'], {
    cwd: mainRepo,
    capture: true,
  });
  const items = JSON.parse(raw) as Array<{ number: number; isDraft: boolean }>;
  const prs = items.filter(item => !item.isDraft && Number.isInteger(item.number)).map(item => item.number).sort((a, b) => a - b);
  if (prs.length === 0) {
    console.log('try-pr: no open non-draft PRs by jcoble-agents found.');
    return 0;
  }
  console.log(`try-pr: found ready PR(s): ${prs.map(n => `#${n}`).join(', ')}`);
  return runPreview({ mainRepo, previewDir, prs, ...opts });
}

async function runAdopt(mainRepo: string, lane: string, dryRun: boolean): Promise<number> {
  const laneDir = join(resolveWorktreesBase(), lane);
  if (dryRun) {
    console.log(`try-pr dry-run (--adopt ${lane}):`);
    console.log(`  lane dir: ${laneDir}${existsSync(laneDir) ? ' (existing)' : ' (will run scripts/lane.sh adopt)'}`);
    console.log(`  launch:   hybrid:dev in ${laneDir}`);
    return 0;
  }
  if (!existsSync(laneDir)) {
    await runChecked('bash', [join(mainRepo, 'scripts', 'lane.sh'), 'adopt', lane], { cwd: mainRepo });
  } else if (!existsSync(join(laneDir, '.lane'))) {
    throw new Error(`${laneDir} already exists without a .lane file.`);
  } else {
    console.log(`try-pr: reusing adopted lane worktree at ${laneDir}`);
  }
  if (existsSync(join(laneDir, 'web', 'pnpm-lock.yaml')) && !existsSync(join(laneDir, 'web', 'node_modules'))) {
    console.log('try-pr: installing web dependencies in adopted lane');
    await runChecked('pnpm', ['--dir', 'web', 'install', '--frozen-lockfile'], { cwd: laneDir });
  }
  const vitePort = await findFreeLoopbackPort(deriveVitePort(ownSettingsFor(laneDir).offset));
  const hybridUrl = `http://127.0.0.1:${vitePort}/`;
  const launchEnv: NodeJS.ProcessEnv = { ...process.env, ASSEMBLY_HYBRID_URL: hybridUrl };
  delete launchEnv.ASSEMBLY_WEBVIEW_URL;
  console.log(`try-pr: launching hybrid:dev in adopted lane ${laneDir} (vite: ${hybridUrl})`);
  const result = await spawnOwned(process.execPath, [join(laneDir, 'scripts', 'hybrid-dev.ts')], {
    cwd: laneDir,
    env: launchEnv,
  });
  return result.status;
}

async function runNote(mainRepo: string, pr: number, feedback: string, shot?: string): Promise<number> {
  const raw = await runChecked('gh', ['pr', 'view', String(pr), '--json', 'title,headRefName'], {
    cwd: mainRepo,
    capture: true,
  });
  const meta = JSON.parse(raw) as { title?: string; headRefName?: string };
  const taskId = extractTaskId(meta.title ?? '', meta.headRefName ?? '');
  let body = feedback;
  let driveUrl: string | null = null;

  if (shot) {
    const shotPath = resolve(shot);
    if (!existsSync(shotPath) || !statSync(shotPath).isFile()) {
      throw new Error(`Screenshot file does not exist or is not a file: ${shotPath}`);
    }
    if (!taskId) {
      throw new Error(
        `Could not extract a TSK-XXXX task ID from PR #${pr} (title="${meta.title ?? ''}", branch="${meta.headRefName ?? ''}"). `
        + 'Uploading with --shot requires a TSK-XXXX task ID.',
      );
    }
    const evidenceBin = findEvidenceBinary();
    if (!evidenceBin) {
      throw new Error(
        'Cannot upload --shot: ~/.local/bin/evidence was not found (or not executable). '
        + 'Copy ~/.local/bin/evidence from Workbox into ~/.local/bin/evidence and configure rclone ("gdrive" remote), '
        + 'or re-run without --shot to post text-only feedback.',
      );
    }
    if (!findExecutableOnPath('rclone')) {
      throw new Error(
        'Cannot upload --shot: rclone is not installed on PATH. '
        + 'On macOS install with: brew install rclone && rclone config (create a remote named "gdrive"), '
        + 'or re-run without --shot to post text-only feedback.',
      );
    }
    const evidenceEnv: NodeJS.ProcessEnv = { ...process.env };
    delete evidenceEnv.GH_REPO;
    delete evidenceEnv.GIT_DIR;
    delete evidenceEnv.GIT_WORK_TREE;
    const out = await runChecked(
      evidenceBin,
      ['add', shotPath, '--task', taskId, '--project', 'Assembly', '--desc', `PR #${pr} review note`],
      { cwd: tmpdir(), env: evidenceEnv, capture: true },
    );
    driveUrl = extractDriveUrl(out);
    if (driveUrl) {
      body = `${feedback}\n\nScreenshot: ${driveUrl}`;
    } else {
      console.warn('try-pr: evidence add succeeded but no Drive URL was found in output.');
    }
  }

  await runChecked('gh', ['pr', 'comment', String(pr), '--body', body], { cwd: mainRepo });
  console.log(`try-pr: posted comment on PR #${pr}${taskId ? ` (${taskId})` : ''}${driveUrl ? ` with ${driveUrl}` : ''}`);
  return 0;
}

function runStatus(previewDir: string): number {
  const exists = existsSync(previewDir);
  const settings = ownSettingsFor(previewDir);
  const locks = checkPreviewLocks(settings.home);
  const state = exists ? readPreviewState(previewDir) : null;
  console.log(`Preview worktree: ${previewDir} (${exists ? 'present' : 'not created'})`);
  console.log(`Isolated profile: ${settings.home} (${existsSync(settings.home) ? 'present' : 'not created'})`);
  console.log(`Running status:   ${locks.length === 0 ? 'stopped / unlocked' : `RUNNING (${locks.join('; ')})`}`);
  console.log(`Ports:            backend=127.0.0.1:${settings.port}, vite=127.0.0.1:${deriveVitePort(settings.offset)}`);
  if (state?.branch) {
    console.log(`Loaded branch:    origin/${state.branch}@${(state.branchSha ?? 'unknown').slice(0, 7)} (${state.release ? 'release' : 'debug'})`);
  } else if (state && state.prs.length > 0) {
    const prList = state.prs.map(pr => `#${pr}@${(state.headShas[pr] ?? 'unknown').slice(0, 7)}`).join(', ');
    console.log(`Loaded PR(s):     ${prList} (${state.release ? 'release' : 'debug'})`);
  } else {
    console.log('Loaded preview:   none');
  }
  return 0;
}

async function runClean(mainRepo: string, previewDir: string): Promise<number> {
  if (!existsSync(previewDir)) {
    await spawnOwned('git', ['-C', mainRepo, 'worktree', 'prune'], { capture: true });
    const predicted = ownSettingsFor(previewDir).home;
    if (existsSync(predicted)) {
      ensurePreviewUnlocked(predicted);
      assertPreviewProfilePath(predicted, previewDir);
      rmSync(predicted, { recursive: true, force: true });
      console.log(`try-pr: removed orphaned preview profile ${predicted}`);
    } else {
      console.log(`try-pr: preview worktree does not exist (${previewDir})`);
    }
    return 0;
  }
  if (existsSync(join(previewDir, '.lane'))) {
    throw new Error(`Refusing to clean ${previewDir}: unexpected .lane file found.`);
  }
  const home = ownSettingsFor(previewDir).home;
  ensurePreviewUnlocked(home);
  ensurePreviewUnlocked(join(previewDir, FRESH_PROFILE_DIR_NAME));
  assertPreviewProfilePath(home, previewDir);

  if (spawnSync('git', ['-C', previewDir, 'rev-parse', '--verify', '-q', 'MERGE_HEAD']).status === 0) {
    await spawnOwned('git', ['-C', previewDir, 'merge', '--abort'], { capture: true });
  }
  await runChecked('git', ['-C', mainRepo, 'worktree', 'remove', '--force', previewDir]);
  await spawnOwned('git', ['-C', mainRepo, 'worktree', 'prune'], { capture: true });
  if (existsSync(home)) rmSync(home, { recursive: true, force: true });
  console.log(`try-pr: removed preview worktree (${previewDir}) and isolated profile (${home})`);
  return 0;
}

export async function main(argv: string[]): Promise<number> {
  const command = parseTryPrArgs(argv);
  if (command.kind === 'help') {
    console.log(USAGE);
    return 0;
  }
  const mainRepo = resolveMainRepo(process.cwd());
  const previewDir = resolvePreviewDir();

  switch (command.kind) {
    case 'status':
      return runStatus(previewDir);
    case 'clean':
      return runClean(mainRepo, previewDir);
    case 'adopt':
      return runAdopt(mainRepo, command.lane, command.dryRun);
    case 'note':
      return runNote(mainRepo, command.pr, command.feedback, command.shot);
    case 'ready':
      return runReady(mainRepo, previewDir, command);
    case 'pull': {
      const state = readPreviewState(previewDir);
      if (!state || (!state.branch && state.prs.length === 0)) {
        throw new Error(`No active preview state found at ${join(previewDir, PREVIEW_STATE_FILE)}. Run "pnpm try-pr <pr1> ..." or "pnpm try-pr --branch <name>" first.`);
      }
      return runPreview({
        mainRepo,
        previewDir,
        ...(state.branch ? { branch: state.branch } : { prs: state.prs }),
        release: command.release ?? state.release,
        seed: command.seed,
        fresh: command.fresh,
        keepDb: command.keepDb,
        dryRun: command.dryRun,
        isPull: true,
      });
    }
    case 'branch': {
      const { branch, release, seed, fresh, keepDb, dryRun } = command;
      return runPreview({ mainRepo, previewDir, branch, release, seed, fresh, keepDb, dryRun });
    }
    case 'prs': {
      const { prs, release, seed, fresh, keepDb, dryRun } = command;
      return runPreview({ mainRepo, previewDir, prs, release, seed, fresh, keepDb, dryRun });
    }
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  void (async () => {
    process.once('SIGINT', onSignal);
    process.once('SIGTERM', onSignal);
    try {
      process.exitCode = await main(process.argv.slice(2));
    } catch (error) {
      console.error(`try-pr: ${error instanceof Error ? error.message : String(error)}`);
      process.exitCode = (error as { exitCode?: number }).exitCode ?? 1;
    } finally {
      process.removeListener('SIGINT', onSignal);
      process.removeListener('SIGTERM', onSignal);
    }
  })();
}

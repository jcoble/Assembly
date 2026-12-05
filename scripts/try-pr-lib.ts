import { execFileSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { accessSync, constants, existsSync, mkdirSync, readFileSync, realpathSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { homedir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { hardContract } from './dev-remote-identity.ts';
import { profileFor, safePath } from './seed-dev.ts';

export const PREVIEW_STATE_FILE = '.preview-state.json';
export const PREVIEW_WEB_LOCK_FILE = '.preview-web-lock';

export type PreviewState = {
  prs: number[];
  headShas: Record<number, string>;
  branch?: string;
  branchSha?: string;
  release: boolean;
};

export type OwnSettings = {
  port: number;
  home: string;
  tokenFile: string;
  remotePort: number;
  remoteTokenFile: string;
  adapters: string;
  offset: number;
};

export type LayerName = 'web' | 'dotnet' | 'desktop';

export type ChangedSummary = {
  layers: LayerName[];
  estimate: string;
  contractFiles: string[];
  schemaFiles: string[];
};

export type DbAction = 'wipe-fresh' | 'reseed' | 'keep';

export type ParsedCommand =
  | { kind: 'help' }
  | { kind: 'prs'; prs: number[]; release: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean }
  | { kind: 'branch'; branch: string; release: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean }
  | { kind: 'ready'; release: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean }
  | { kind: 'pull'; release?: boolean; fresh: boolean; keepDb: boolean; dryRun: boolean }
  | { kind: 'adopt'; lane: string; dryRun: boolean }
  | { kind: 'note'; pr: number; feedback: string; shot?: string }
  | { kind: 'status' }
  | { kind: 'clean' };

const PROTECTED_LANES = new Set([
  'main', 'base', 'rail', 'remote',
  'assembly-dotnet', 'assembly-dotnet-base', 'assembly-dotnet-rail', 'assembly-remote',
]);

function parsePrNumber(raw: string): number {
  const cleaned = raw.startsWith('#') ? raw.slice(1) : raw;
  if (!/^[1-9][0-9]*$/.test(cleaned)) throw new Error(`Invalid PR number: ${raw}`);
  return Number.parseInt(cleaned, 10);
}

export function normalizeBranchName(raw: string): string {
  const trimmed = raw.trim().replace(/^(?:refs\/remotes\/origin\/|refs\/heads\/|origin\/)/, '');
  if (
    !trimmed
    || trimmed.startsWith('-')
    || trimmed.startsWith('/')
    || trimmed.endsWith('/')
    || trimmed.endsWith('.')
    || trimmed.endsWith('.lock')
    || trimmed.includes('..')
    || trimmed.includes('//')
    || trimmed.includes('@{')
    || /[\s~^:?*[\]\\]/.test(trimmed)
  ) {
    throw new Error(`Invalid branch name: ${raw || '(missing)'}`);
  }
  return trimmed;
}

export function parseTryPrArgs(argv: string[]): ParsedCommand {
  if (argv.length === 0) throw new Error('Missing arguments. Run "pnpm try-pr --help" for usage.');
  if (argv.includes('--help') || argv.includes('-h')) return { kind: 'help' };

  const [first, ...rest] = argv;
  if (first === 'status') {
    if (rest.length > 0) throw new Error(`Unexpected arguments for status: ${rest.join(' ')}`);
    return { kind: 'status' };
  }
  if (first === 'clean') {
    if (rest.length > 0) throw new Error(`Unexpected arguments for clean: ${rest.join(' ')}`);
    return { kind: 'clean' };
  }
  if (first === '--adopt') {
    let lane = '';
    let dryRun = false;
    for (let i = 0; i < rest.length; i++) {
      const arg = rest[i];
      if (arg === '--dry-run') dryRun = true;
      else if (!arg.startsWith('--') && !lane) lane = arg;
      else throw new Error(`Unknown or duplicate argument for --adopt: ${arg}`);
    }
    if (!lane || !/^[a-z0-9][a-z0-9-]*$/.test(lane) || PROTECTED_LANES.has(lane)) {
      throw new Error(`Invalid lane name for --adopt: ${lane || '(missing)'}`);
    }
    return { kind: 'adopt', lane, dryRun };
  }
  if (first === 'note') {
    const positionals: string[] = [];
    let shot: string | undefined;
    for (let i = 0; i < rest.length; i++) {
      const arg = rest[i];
      if (arg === '--shot') {
        const next = rest[++i];
        if (!next || next.startsWith('--')) throw new Error('--shot requires a file path.');
        if (shot) throw new Error('Duplicate --shot argument.');
        shot = next;
      } else if (arg.startsWith('--')) {
        throw new Error(`Unknown flag for note: ${arg}`);
      } else {
        positionals.push(arg);
      }
    }
    if (positionals.length < 2) throw new Error('Usage: pnpm try-pr note <pr-num> "<feedback>" [--shot <png>]');
    const pr = parsePrNumber(positionals[0]);
    const feedback = positionals.slice(1).join(' ').trim();
    if (!feedback) throw new Error('Feedback text cannot be empty.');
    return { kind: 'note', pr, feedback, shot };
  }
  if (first === 'pull') {
    let release: boolean | undefined;
    let fresh = false;
    let keepDbExplicit = false;
    let dryRun = false;
    for (const arg of rest) {
      if (arg === '--release') release = true;
      else if (arg === '--debug') release = false;
      else if (arg === '--fresh') fresh = true;
      else if (arg === '--keep-db') keepDbExplicit = true;
      else if (arg === '--dry-run') dryRun = true;
      else throw new Error(`Unknown argument for pull: ${arg}`);
    }
    if (fresh && keepDbExplicit) throw new Error('Cannot combine --fresh and --keep-db.');
    return { kind: 'pull', release, fresh, keepDb: !fresh, dryRun };
  }

  let ready = false;
  let branch = '';
  let release = false;
  let fresh = false;
  let keepDb = false;
  let dryRun = false;
  const prs: number[] = [];
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--ready') ready = true;
    else if (arg === '--branch') {
      const next = argv[++i];
      if (!next || next.startsWith('--')) throw new Error('--branch requires a branch name.');
      if (branch) throw new Error('Duplicate --branch argument.');
      branch = normalizeBranchName(next);
    } else if (arg.startsWith('--branch=')) {
      if (branch) throw new Error('Duplicate --branch argument.');
      branch = normalizeBranchName(arg.slice('--branch='.length));
    } else if (arg === '--release') release = true;
    else if (arg === '--fresh') fresh = true;
    else if (arg === '--keep-db') keepDb = true;
    else if (arg === '--dry-run') dryRun = true;
    else if (arg.startsWith('--')) throw new Error(`Unknown flag: ${arg}`);
    else {
      const pr = parsePrNumber(arg);
      if (!prs.includes(pr)) prs.push(pr);
    }
  }
  if (fresh && keepDb) throw new Error('Cannot combine --fresh and --keep-db.');
  if (branch && ready) throw new Error('Cannot combine --branch with --ready.');
  if (branch && prs.length > 0) throw new Error('Cannot combine --branch with explicit PR numbers.');
  if (ready && prs.length > 0) throw new Error('Cannot combine --ready with explicit PR numbers.');
  if (branch) return { kind: 'branch', branch, release, fresh, keepDb, dryRun };
  if (ready) return { kind: 'ready', release, fresh, keepDb, dryRun };
  if (prs.length === 0) throw new Error('Specify PR number(s), --branch <name>, --ready, pull, --adopt, note, status, or clean.');
  return { kind: 'prs', prs, release, fresh, keepDb, dryRun };
}

export function resolveWorktreesBase(options: {
  env?: NodeJS.ProcessEnv;
  platform?: NodeJS.Platform;
  userHome?: string;
  hasVolumesFiles?: boolean;
} = {}): string {
  const env = options.env ?? process.env;
  const platform = options.platform ?? process.platform;
  const userHome = options.userHome ?? homedir();
  const configured = env.ASSEMBLY_WORKTREES_DIR?.trim();
  if (configured) return resolve(configured);
  const hasVolumes = options.hasVolumesFiles ?? existsSync('/Volumes/Files');
  if (platform === 'darwin' && hasVolumes) return '/Volumes/Files/assembly-worktrees';
  return join(userHome, 'dev', 'work', 'worktrees', 'Assembly');
}

export function resolvePreviewDir(options: Parameters<typeof resolveWorktreesBase>[0] = {}): string {
  return join(resolveWorktreesBase(options), '_preview');
}

export function expectedPreviewProfile(previewDir: string, userHome = homedir()): string {
  if (
    existsSync(join(previewDir, 'desktop', 'Cargo.toml'))
    && existsSync(join(previewDir, 'dotnet', 'Assembly.Desktop', 'Assembly.Desktop.csproj'))
  ) {
    return profileFor(previewDir, userHome).home;
  }
  const canonical = safePath(previewDir, false);
  const key = createHash('sha256').update(canonical).digest('hex').slice(0, 16);
  const name = basename(canonical).replace(/[^a-zA-Z0-9-]/g, '-');
  return safePath(join(userHome, 'assembly-dev', 'worktrees', `${name}-${key}`), false);
}

export function ownSettingsFor(previewDir: string, userHome = homedir()): OwnSettings {
  const home = expectedPreviewProfile(previewDir, userHome);
  const offset = Number.parseInt(home.slice(-8), 16) % 9000;
  return {
    port: 20000 + offset,
    home,
    tokenFile: join(home, 'env'),
    remotePort: 30000 + offset,
    remoteTokenFile: `.config/assembly-dev-${basename(home)}/env`,
    adapters: join(home, 'adapters'),
    offset,
  };
}

export function deriveVitePort(homeOrOffset: string | number): number {
  const offset = typeof homeOrOffset === 'number'
    ? ((Math.trunc(homeOrOffset) % 9000) + 9000) % 9000
    : Number.parseInt(homeOrOffset.slice(-8), 16) % 9000;
  return 5280 + (offset % 1000);
}

export function isLoopbackPortFree(port: number): Promise<boolean> {
  return new Promise(resolveFree => {
    const server = createServer();
    server.unref();
    server.once('error', () => resolveFree(false));
    server.once('listening', () => server.close(() => resolveFree(true)));
    server.listen({ host: '127.0.0.1', port, exclusive: true });
  });
}

export async function findFreeLoopbackPort(startPort: number, maxSteps = 100): Promise<number> {
  const base = startPort === 5180 ? 5280 : startPort;
  for (let step = 0; step < maxSteps; step++) {
    const candidate = base + step;
    if (candidate === 5180) continue;
    if (candidate > 65535) break;
    if (await isLoopbackPortFree(candidate)) return candidate;
  }
  throw new Error(`No free loopback port found in range ${base}..${Math.min(65535, base + maxSteps - 1)}.`);
}

function isPidAlive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return (error as NodeJS.ErrnoException).code === 'EPERM';
  }
}

function readProcessIdentity(pid: number): string | undefined | null {
  try {
    return execFileSync('ps', ['-p', String(pid), '-o', 'lstart=', '-o', 'command='], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
    }).trim() || undefined;
  } catch (error) {
    if ((error as { status?: number }).status === 1) return undefined;
    return null;
  }
}

export function checkPreviewLocks(home: string): string[] {
  if (!existsSync(home)) return [];
  const issues: string[] = [];

  const launcherPath = join(home, 'launcher.lock');
  if (existsSync(launcherPath)) {
    try {
      const parsed = JSON.parse(readFileSync(launcherPath, 'utf8')) as { launcher?: unknown };
      const pid = parsed?.launcher;
      if (!Number.isSafeInteger(pid) || (pid as number) <= 1) {
        issues.push('malformed launcher.lock');
      } else if (isPidAlive(pid as number)) {
        issues.push(`launcher.lock held by pid ${pid}`);
      }
    } catch {
      issues.push('unreadable or malformed launcher.lock');
    }
  }

  const backendLockPath = join(home, 'backend.lock.pid');
  if (existsSync(backendLockPath)) {
    try {
      const raw = readFileSync(backendLockPath, 'utf8').trim();
      if (!/^[1-9][0-9]*$/.test(raw)) {
        issues.push('malformed backend.lock.pid');
      } else {
        const pid = Number.parseInt(raw, 10);
        if (isPidAlive(pid)) issues.push(`backend.lock.pid held by pid ${pid}`);
      }
    } catch {
      issues.push('unreadable backend.lock.pid');
    }
  }

  const ownerPath = join(home, 'app-dev-owner.json');
  if (existsSync(ownerPath)) {
    try {
      const parsed = JSON.parse(readFileSync(ownerPath, 'utf8')) as { pid?: unknown; identity?: unknown };
      const pid = parsed?.pid;
      const expectedIdentity = parsed?.identity;
      if (!Number.isSafeInteger(pid) || (pid as number) <= 1 || typeof expectedIdentity !== 'string' || !expectedIdentity.trim()) {
        issues.push('malformed app-dev-owner.json');
      } else if (isPidAlive(pid as number)) {
        const actual = readProcessIdentity(pid as number);
        if (actual === null || actual === expectedIdentity) {
          issues.push(`app-dev-owner.json held by pid ${pid}`);
        }
      }
    } catch {
      issues.push('unreadable or malformed app-dev-owner.json');
    }
  }

  return issues;
}

export function ensurePreviewUnlocked(home: string): void {
  const issues = checkPreviewLocks(home);
  if (issues.length > 0) {
    throw new Error(`Preview app is running or locked (${issues.join('; ')}). Close the preview app first.`);
  }
}

export function hashFileSha256(filePath: string): string {
  return createHash('sha256').update(readFileSync(filePath)).digest('hex');
}

export function webLockStatus(previewDir: string): {
  needed: boolean;
  currentHash: string | null;
  savedHash: string | null;
  reason: string;
} {
  const lockfile = join(previewDir, 'web', 'pnpm-lock.yaml');
  if (!existsSync(lockfile)) {
    return { needed: false, currentHash: null, savedHash: null, reason: 'no web/pnpm-lock.yaml' };
  }
  const currentHash = hashFileSha256(lockfile);
  const stampFile = join(previewDir, PREVIEW_WEB_LOCK_FILE);
  const savedHash = existsSync(stampFile) ? readFileSync(stampFile, 'utf8').trim() : null;
  if (!existsSync(join(previewDir, 'web', 'node_modules'))) {
    return { needed: true, currentHash, savedHash, reason: 'web/node_modules missing' };
  }
  if (!savedHash) {
    return { needed: true, currentHash, savedHash, reason: `${PREVIEW_WEB_LOCK_FILE} missing` };
  }
  if (savedHash !== currentHash) {
    return { needed: true, currentHash, savedHash, reason: 'web/pnpm-lock.yaml changed' };
  }
  return { needed: false, currentHash, savedHash, reason: 'web lockfile unchanged' };
}

export function writePreviewWebLock(previewDir: string, hash: string): void {
  const target = join(previewDir, PREVIEW_WEB_LOCK_FILE);
  const temp = `${target}.${process.pid}.tmp`;
  writeFileSync(temp, `${hash}\n`, 'utf8');
  renameSync(temp, target);
}

export function isSchemaFile(file: string): boolean {
  return !/\.md$/i.test(file) && /(^|\/)Persistence\/|Schema|(^|\/)(Assembly\.)?DevSeed\//.test(file);
}

export function classifyChangedFiles(files: string[], release: boolean): ChangedSummary {
  const layers = new Set<LayerName>();
  for (const file of files) {
    if (
      file.startsWith('web/')
      && !file.startsWith('web/node_modules/')
      && !file.startsWith('web/build/')
      && !file.startsWith('web/.svelte-kit/')
      && !file.startsWith('web/.vite/')
    ) {
      layers.add('web');
    } else if (
      file.startsWith('dotnet/')
      || /^(Directory\.[^/]+\.(props|targets)|[Nn]u[Gg]et\.[Cc]onfig|global\.json)$/.test(file)
    ) {
      layers.add('dotnet');
    } else if (file.startsWith('desktop/') && !file.startsWith('desktop/target/')) {
      layers.add('desktop');
    }
  }
  const ordered: LayerName[] = (['web', 'dotnet', 'desktop'] as const).filter(layer => layers.has(layer));
  let minSec = 0;
  let maxSec = 0;
  if (release) {
    minSec += 5; maxSec += 15; // web build
    minSec += 10; maxSec += 25; // dotnet publish -c Release
    minSec += 30; maxSec += 90; // cargo build --release
  } else {
    if (layers.has('web')) { minSec += 2; maxSec += 5; }
    if (layers.has('dotnet')) { minSec += 5; maxSec += 15; }
    if (layers.has('desktop')) { minSec += 15; maxSec += 45; }
    if (ordered.length === 0) { minSec = 2; maxSec = 4; }
  }
  return {
    layers: ordered,
    estimate: `~${minSec}-${maxSec}s`,
    contractFiles: files.filter(hardContract),
    schemaFiles: files.filter(isSchemaFile),
  };
}

export function samePrSet(previous: number[] | undefined, next: number[]): boolean {
  if (!previous || previous.length === 0) return false;
  const a = [...new Set(previous)].sort((x, y) => x - y);
  const b = [...new Set(next)].sort((x, y) => x - y);
  return a.length === b.length && a.every((value, index) => value === b[index]);
}

export function samePreviewTarget(
  previous: PreviewState | null,
  next: { prs?: number[]; branch?: string },
): boolean {
  if (!previous) return false;
  if (next.branch) return previous.branch === next.branch && previous.prs.length === 0;
  return !previous.branch && samePrSet(previous.prs, next.prs ?? []);
}

export function decideDbAction(options: {
  fresh: boolean;
  keepDb: boolean;
  samePrSet: boolean;
  schemaChanged: boolean;
}): DbAction {
  if (options.fresh) return 'wipe-fresh';
  if (options.schemaChanged || !options.samePrSet) return 'reseed';
  return options.keepDb ? 'keep' : 'reseed';
}

export function extractTaskId(title: string, headRefName: string): string | null {
  const pattern = /(?:^|[^a-z0-9])(tsk-\d+)(?:$|[^a-z0-9])/i;
  const fromTitle = pattern.exec(title)?.[1];
  if (fromTitle) return fromTitle.toUpperCase();
  const fromBranch = pattern.exec(headRefName)?.[1];
  return fromBranch ? fromBranch.toUpperCase() : null;
}

export function extractDriveUrl(evidenceOutput: string): string | null {
  const urls = evidenceOutput.match(/https:\/\/drive\.google\.com\/[^\s)]+/g) ?? [];
  if (urls.length === 0) return null;
  return urls.find(url => !url.includes('/drive/folders/')) ?? urls[0];
}

export function readPreviewState(previewDir: string): PreviewState | null {
  const statePath = join(previewDir, PREVIEW_STATE_FILE);
  if (!existsSync(statePath)) return null;
  try {
    const parsed = JSON.parse(readFileSync(statePath, 'utf8')) as Partial<PreviewState>;
    const prs = Array.isArray(parsed.prs)
      ? (parsed.prs.filter(n => Number.isInteger(n) && n > 0) as number[])
      : [];
    const branch = typeof parsed.branch === 'string' && parsed.branch.trim() ? parsed.branch.trim() : undefined;
    const branchSha = typeof parsed.branchSha === 'string' && parsed.branchSha.trim() ? parsed.branchSha.trim() : undefined;
    if (prs.length === 0 && !branch) return null;
    const headShas: Record<number, string> = {};
    if (parsed.headShas && typeof parsed.headShas === 'object') {
      for (const [k, v] of Object.entries(parsed.headShas)) {
        const num = Number.parseInt(k, 10);
        if (Number.isInteger(num) && typeof v === 'string') headShas[num] = v;
      }
    }
    return { prs, headShas, ...(branch ? { branch } : {}), ...(branchSha ? { branchSha } : {}), release: Boolean(parsed.release) };
  } catch {
    return null;
  }
}

export function writePreviewState(previewDir: string, state: PreviewState): void {
  mkdirSync(previewDir, { recursive: true });
  const target = join(previewDir, PREVIEW_STATE_FILE);
  const temp = `${target}.${process.pid}.tmp`;
  writeFileSync(temp, `${JSON.stringify(state, null, 2)}\n`, 'utf8');
  renameSync(temp, target);
}

function runGitSync(cwd: string, args: string[]): { status: number; stdout: string; stderr: string } {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8' });
  if (result.error) throw result.error;
  return { status: result.status ?? 1, stdout: result.stdout ?? '', stderr: result.stderr ?? '' };
}

function mustGitSync(cwd: string, args: string[]): string {
  const result = runGitSync(cwd, args);
  if (result.status !== 0) {
    throw new Error(`git ${args.join(' ')} failed (${result.status}): ${(result.stderr || result.stdout).trim()}`);
  }
  return result.stdout.trim();
}

export function recoverPreviewWorktree(previewDir: string, baseRef = 'origin/main'): void {
  if (runGitSync(previewDir, ['rev-parse', '--verify', '-q', 'MERGE_HEAD']).status === 0) {
    mustGitSync(previewDir, ['merge', '--abort']);
  }
  mustGitSync(previewDir, ['checkout', '--detach', '--force', baseRef]);
  mustGitSync(previewDir, ['clean', '-fd', '-e', PREVIEW_STATE_FILE, '-e', PREVIEW_WEB_LOCK_FILE]);
}

export function checkoutPreviewBranch(previewDir: string, branchRef: string): void {
  recoverPreviewWorktree(previewDir, branchRef);
}

export function mergePrCommits(
  previewDir: string,
  entries: Array<{ pr: number; sha: string }>,
  baseRef = 'origin/main',
): { ok: true } | { ok: false; pr: number; conflicts: string[]; detail: string } {
  recoverPreviewWorktree(previewDir, baseRef);
  for (const entry of entries) {
    const merged = runGitSync(previewDir, [
      '-c', 'user.name=Assembly Preview',
      '-c', 'user.email=preview@assembly.local',
      'merge', '--no-edit', '--no-ff', entry.sha,
    ]);
    if (merged.status !== 0) {
      const conflicts = runGitSync(previewDir, ['diff', '--name-only', '--diff-filter=U'])
        .stdout.split('\n').map(line => line.trim()).filter(Boolean);
      const detail = (merged.stderr || merged.stdout).trim();
      recoverPreviewWorktree(previewDir, baseRef);
      return { ok: false, pr: entry.pr, conflicts, detail };
    }
  }
  return { ok: true };
}

export function resolveMainRepo(cwd: string): string {
  const res = runGitSync(cwd, ['rev-parse', '--path-format=absolute', '--git-common-dir']);
  if (res.status !== 0) throw new Error(`Not inside an Assembly git repository: ${res.stderr.trim()}`);
  const common = res.stdout.trim();
  return basename(common) === '.git' ? dirname(common) : common;
}

export function assertPreviewProfilePath(home: string, previewDir: string, userHome = homedir()): void {
  const canonical = safePath(home, false);
  const expected = expectedPreviewProfile(previewDir, userHome);
  const worktreesRoot = `${join(realpathSync(userHome), 'assembly-dev', 'worktrees')}/`;
  if (canonical !== expected || !canonical.startsWith(worktreesRoot)) {
    throw new Error(`Refusing destructive operation on non-preview profile path: ${canonical}`);
  }
}

export function findExecutableOnPath(name: string, envPath = process.env.PATH ?? ''): string | null {
  for (const dir of envPath.split(':').filter(Boolean)) {
    const candidate = join(dir, name);
    try {
      if (statSync(candidate).isFile()) {
        accessSync(candidate, constants.X_OK);
        return candidate;
      }
    } catch { /* continue */ }
  }
  return null;
}

export function findEvidenceBinary(userHome = homedir(), envPath = process.env.PATH ?? ''): string | null {
  const localPath = join(userHome, '.local', 'bin', 'evidence');
  if (existsSync(localPath)) {
    try {
      accessSync(localPath, constants.X_OK);
      return localPath;
    } catch { /* fall through */ }
  }
  return findExecutableOnPath('evidence', envPath);
}

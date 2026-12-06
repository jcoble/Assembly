import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { FRESH_PROFILE_DIR_NAME, PROFILE_DIR_NAME } from './seed-dev.ts';

export const PREVIEW_STATE_FILE = '.preview-state.json';
export const PREVIEW_WEB_LOCK_FILE = '.preview-web-lock';

export function isSchemaFile(file: string): boolean {
  return !/\.md$/i.test(file) && /(^|\/)Persistence\/|Schema|(^|\/)(Assembly\.)?DevSeed\//.test(file);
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

export function ensureProfileGitExclude(repoDir: string): void {
  const commonDir = mustGitSync(repoDir, ['rev-parse', '--path-format=absolute', '--git-common-dir']);
  const excludePath = join(commonDir, 'info', 'exclude');
  mkdirSync(dirname(excludePath), { recursive: true });
  const existing = existsSync(excludePath) ? readFileSync(excludePath, 'utf8') : '';
  const lines = new Set(existing.split(/\r?\n/).map(line => line.trim()));
  const missing = [`${PROFILE_DIR_NAME}/`, `${FRESH_PROFILE_DIR_NAME}/`].filter(entry => !lines.has(entry));
  if (missing.length === 0) return;
  const prefix = existing.length > 0 && !existing.endsWith('\n') ? '\n' : '';
  const temp = `${excludePath}.${process.pid}.tmp`;
  writeFileSync(temp, `${existing}${prefix}${missing.join('\n')}\n`, 'utf8');
  renameSync(temp, excludePath);
}

export function hasSchemaChangeBetween(repoDir: string, prevSha: string, nextSha: string): boolean {
  if (!prevSha || !nextSha || prevSha === nextSha) return false;
  const diff = runGitSync(repoDir, ['diff', '--name-only', `${prevSha}..${nextSha}`]);
  if (diff.status !== 0) return false;
  return diff.stdout.split('\n').some(line => line && isSchemaFile(line));
}

export function hasPrPreviewSchemaChange(
  repoDir: string,
  previous: { prs: number[]; headShas: Record<number, string>; baseSha?: string } | null,
  prs: number[],
  mainSha: string,
  headShas: Record<number, string>,
): boolean {
  if (!previous || previous.prs.length === 0) return false;
  const a = [...new Set(previous.prs)].sort((x, y) => x - y);
  const b = [...new Set(prs)].sort((x, y) => x - y);
  if (a.length !== b.length || !a.every((value, index) => value === b[index])) return false;
  if (previous.baseSha && hasSchemaChangeBetween(repoDir, previous.baseSha, mainSha)) return true;
  return prs.some(pr => hasSchemaChangeBetween(repoDir, previous.headShas[pr], headShas[pr]));
}

const CONTRACT_FILES = [
  'scripts/seed-dev.ts',
  'scripts/app-dev.ts',
  'dotnet/Assembly.DevSeed/SeedProfile.cs',
] as const;

function verifyWorktreeProfileContract(
  sources: { seedDev: string | null; appDev: string | null; seedProfile: string | null },
  label: string,
): void {
  const seedOk = Boolean(sources.seedDev && (sources.seedDev.includes("'.assembly-profile'") || sources.seedDev.includes('".assembly-profile"')));
  const csOk = Boolean(sources.seedProfile && sources.seedProfile.includes('".assembly-profile"'));
  const appOk = Boolean(sources.appDev && !/\bseedIfEmpty\b/.test(sources.appDev));
  if (!seedOk || !csOk || !appOk) {
    throw new Error(
      `Target ${label} predates worktree-contained profiles (${PROFILE_DIR_NAME}). `
      + 'Merge or rebase onto origin/main first so preview helpers agree on the profile contract.',
    );
  }
}

export function assertTargetSupportsWorktreeProfile(repoDir: string, ref: string, label: string): void {
  const readAt = (file: string): string | null => {
    const res = runGitSync(repoDir, ['show', `${ref}:${file}`]);
    return res.status === 0 ? res.stdout : null;
  };
  verifyWorktreeProfileContract({
    seedDev: readAt(CONTRACT_FILES[0]),
    appDev: readAt(CONTRACT_FILES[1]),
    seedProfile: readAt(CONTRACT_FILES[2]),
  }, label);
}

export function assertCheckoutSupportsWorktreeProfile(previewDir: string, label: string): void {
  const readFile = (file: string): string | null => {
    const full = join(previewDir, file);
    return existsSync(full) ? readFileSync(full, 'utf8') : null;
  };
  verifyWorktreeProfileContract({
    seedDev: readFile(CONTRACT_FILES[0]),
    appDev: readFile(CONTRACT_FILES[1]),
    seedProfile: readFile(CONTRACT_FILES[2]),
  }, label);
}

export function recoverPreviewWorktree(previewDir: string, baseRef = 'origin/main'): void {
  if (runGitSync(previewDir, ['rev-parse', '--verify', '-q', 'MERGE_HEAD']).status === 0) {
    mustGitSync(previewDir, ['merge', '--abort']);
  }
  mustGitSync(previewDir, ['checkout', '--detach', '--force', baseRef]);
  mustGitSync(previewDir, [
    'clean', '-fd',
    '-e', PREVIEW_STATE_FILE,
    '-e', PREVIEW_WEB_LOCK_FILE,
    '-e', PROFILE_DIR_NAME,
    '-e', FRESH_PROFILE_DIR_NAME,
  ]);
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

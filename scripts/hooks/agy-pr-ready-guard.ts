// Hard `gh pr ready` verification receipt & live bench/pids gate for Antigravity PreToolUse.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { basename, isAbsolute, join, resolve } from 'node:path';
import { expandHome, parseShellPipelines, type ShellStage } from './agy-shell-parse.ts';

export interface VerifyReceipt {
  version: 1;
  sha: string; // exact 40-char git commit SHA
  pr?: number;
  task?: string;
  kind: 'ui' | 'non-ui' | 'docs';
  verdict: 'PASS' | 'FAIL' | 'BLOCKED';
  verifiedAt: string;
  verifiedBy: string;
  remoteTarget?: string;
  providers: Array<{
    provider: string;
    machine: 'local' | 'workbox-test';
    version?: string;
    state: 'PASS' | 'FAIL' | 'BLOCKED' | 'NOT AFFECTED';
    details?: string;
  }>;
  blocked: string[];
  failed: string[];
  screenshots: Array<{ path: string; description: string; driveUrl?: string }>;
  video?: { path: string; seconds: number; driveUrl?: string; chapters?: string[] };
  videoNotApplicableReason?: string;
  inspectedByOrchestrator: boolean;
  inspectedAt?: string;
  inspectedFiles?: string[];
}

export interface PrViewInfo {
  headRefOid: string;
  headRefName: string;
  files: string[];
}

export interface PrReadyDeps {
  receiptsDir?: string;
  homeDir?: string;
  resolvePrInfo?: (query: {
    prArg?: string;
    repoFlag?: string;
    hostnameFlag?: string;
    cwd: string;
    env: Record<string, string>;
  }) => PrViewInfo | null;
  isPidAlive?: (pid: number) => boolean;
}

const GH_GLOBAL_VALUE_FLAGS = new Set(['-R', '--repo', '--hostname']);
const SHA40_RE = /^[0-9a-f]{40}$/i;
const DYNAMIC_DIR_RE = /[$`*?{}()]/;

export function isUiPath(filePath: string): boolean {
  const normalized = filePath.replace(/\\/g, '/').replace(/^\.\//, '');
  return (
    normalized.startsWith('web/src/') ||
    normalized.startsWith('desktop/src/features/') ||
    normalized.startsWith('desktop/src/components/') ||
    normalized === 'desktop/src/main.rs'
  );
}

export function defaultReceiptsDir(homeDir = homedir()): string {
  return process.env.ASSEMBLY_VERIFY_RECEIPTS_DIR || join(homeDir, 'assembly-dev', 'verify-receipts');
}

function defaultIsPidAlive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    const code = (error as NodeJS.ErrnoException).code;
    return code === 'EPERM';
  }
}

function defaultResolvePrInfo(query: {
  prArg?: string;
  repoFlag?: string;
  hostnameFlag?: string;
  cwd: string;
  env: Record<string, string>;
}): PrViewInfo | null {
  const args = ['pr', 'view'];
  if (query.prArg) args.push(query.prArg);
  if (query.repoFlag) args.push('-R', query.repoFlag);
  if (query.hostnameFlag) args.push('--hostname', query.hostnameFlag);
  args.push('--json', 'headRefOid,headRefName,files');

  const env: NodeJS.ProcessEnv = { ...process.env };
  for (const [k, v] of Object.entries(query.env)) {
    env[k] = expandHome(v);
  }

  try {
    const out = execFileSync('gh', args, {
      cwd: query.cwd,
      env,
      encoding: 'utf8',
      timeout: 10000,
      stdio: ['ignore', 'pipe', 'ignore']
    });
    const parsed = JSON.parse(out) as {
      headRefOid?: unknown;
      headRefName?: unknown;
      files?: Array<{ path?: unknown } | string>;
    };
    if (typeof parsed.headRefOid !== 'string' || !SHA40_RE.test(parsed.headRefOid)) return null;
    const files = Array.isArray(parsed.files)
      ? parsed.files
          .map((item) => (typeof item === 'string' ? item : typeof item?.path === 'string' ? item.path : ''))
          .filter(Boolean)
      : [];
    return {
      headRefOid: parsed.headRefOid,
      headRefName: typeof parsed.headRefName === 'string' ? parsed.headRefName : '',
      files
    };
  } catch {
    return null;
  }
}

interface ParsedPrReadyCall {
  undo: boolean;
  prArg?: string;
  repoFlag?: string;
  hostnameFlag?: string;
  env: Record<string, string>;
}

function parsePrReadyStage(stage: ShellStage): ParsedPrReadyCall | null {
  if (basename(stage.cmd) !== 'gh') return null;
  let repoFlag: string | undefined;
  let hostnameFlag: string | undefined;
  let i = 0;

  while (i < stage.args.length && stage.args[i].startsWith('-')) {
    const opt = stage.args[i++];
    if (opt === '-R' || opt === '--repo') { repoFlag = stage.args[i++]; continue; }
    if (opt.startsWith('--repo=')) { repoFlag = opt.slice('--repo='.length); continue; }
    if (opt.startsWith('-R') && opt.length > 2) { repoFlag = opt.slice(2); continue; }
    if (opt === '--hostname') { hostnameFlag = stage.args[i++]; continue; }
    if (opt.startsWith('--hostname=')) { hostnameFlag = opt.slice('--hostname='.length); continue; }
    if (GH_GLOBAL_VALUE_FLAGS.has(opt)) i++;
  }

  if (stage.args[i] !== 'pr' || stage.args[i + 1] !== 'ready') return null;
  const rest = stage.args.slice(i + 2);
  let undo = false;
  let prArg: string | undefined;
  for (let j = 0; j < rest.length; j++) {
    const arg = rest[j];
    if (arg === '--undo') { undo = true; continue; }
    if (arg === '-R' || arg === '--repo') { repoFlag = rest[++j]; continue; }
    if (arg.startsWith('--repo=')) { repoFlag = arg.slice('--repo='.length); continue; }
    if (arg.startsWith('-R') && arg.length > 2) { repoFlag = arg.slice(2); continue; }
    if (arg === '--hostname') { hostnameFlag = rest[++j]; continue; }
    if (arg.startsWith('--hostname=')) { hostnameFlag = arg.slice('--hostname='.length); continue; }
    if (arg.startsWith('-')) continue;
    if (!prArg) prArg = arg;
  }
  return { undo, prArg, repoFlag, hostnameFlag, env: stage.env };
}

function findLiveBenchPids(
  headRefName: string,
  homeDir: string,
  isPidAlive: (pid: number) => boolean
): { pidsFile: string; livePids: number[] } | null {
  const match = /^lane\/([a-z0-9][a-z0-9._-]*)$/i.exec(headRefName.trim());
  if (!match || match[1].includes('..')) return null;
  const laneName = match[1];
  const candidates = [
    join(homeDir, `assembly-dotnet-${laneName}`, 'bench', 'pids'),
    join('/Volumes/Files/assembly-worktrees/.lane-data', laneName, 'bench', 'pids')
  ];
  for (const pidsFile of candidates) {
    if (!existsSync(pidsFile)) continue;
    let raw = '';
    try {
      raw = readFileSync(pidsFile, 'utf8');
    } catch {
      continue;
    }
    const livePids: number[] = [];
    for (const line of raw.split('\n')) {
      const m = /^[A-Za-z_][A-Za-z0-9_]*=(\d+)\s*$/.exec(line.trim());
      if (!m) continue;
      const pid = Number(m[1]);
      if (Number.isInteger(pid) && pid > 0 && isPidAlive(pid)) {
        livePids.push(pid);
      }
    }
    if (livePids.length > 0) return { pidsFile, livePids };
  }
  return null;
}

export function validateVerifyReceipt(
  receipt: unknown,
  expectedSha: string,
  changedFiles: string[],
  receiptPath: string
): string | undefined {
  if (!receipt || typeof receipt !== 'object') {
    return `Blocked: verification receipt ${receiptPath} is not a JSON object.`;
  }
  const r = receipt as Partial<VerifyReceipt>;
  if (r.version !== 1) {
    return `Blocked: verification receipt ${receiptPath} has unsupported version (expected 1).`;
  }
  if (typeof r.sha !== 'string' || !SHA40_RE.test(r.sha) || r.sha.toLowerCase() !== expectedSha.toLowerCase()) {
    return `Blocked: verification receipt ${receiptPath} SHA (${String(r.sha ?? '')}) does not match PR head ${expectedSha}. Re-verify the current commit.`;
  }
  if (r.verdict !== 'PASS') {
    return `Blocked: verification receipt ${receiptPath} has verdict "${String(r.verdict ?? 'missing')}" (must be "PASS").`;
  }
  if (!Array.isArray(r.blocked) || r.blocked.length > 0) {
    return `Blocked: verification receipt ${receiptPath} has unresolved blocked items (${Array.isArray(r.blocked) ? r.blocked.join('; ') : 'invalid blocked field'}).`;
  }
  if (!Array.isArray(r.failed) || r.failed.length > 0) {
    return `Blocked: verification receipt ${receiptPath} has failed items (${Array.isArray(r.failed) ? r.failed.join('; ') : 'invalid failed field'}).`;
  }
  if (Array.isArray(r.providers)) {
    const badProvider = r.providers.find((p) => p && (p.state === 'FAIL' || p.state === 'BLOCKED'));
    if (badProvider) {
      return `Blocked: verification receipt ${receiptPath} has provider ${badProvider.provider} (${badProvider.machine}) in state ${badProvider.state}.`;
    }
  }

  const uiFiles = changedFiles.filter(isUiPath);
  if (uiFiles.length > 0) {
    if (r.kind !== 'ui') {
      return `Blocked: PR changes UI files (${uiFiles[0]}) so receipt ${receiptPath} must have kind: "ui" (got "${String(r.kind ?? '')}").`;
    }
    if (!Array.isArray(r.screenshots) || r.screenshots.length === 0) {
      return `Blocked: UI verification receipt ${receiptPath} must include at least one screenshot.`;
    }
    if (r.inspectedByOrchestrator !== true) {
      return `Blocked: UI verification receipt ${receiptPath} requires inspectedByOrchestrator: true (inspect screenshots and video before marking PR ready).`;
    }
    const video = r.video;
    const hasVideoPath = Boolean(video && typeof video.path === 'string' && video.path.trim().length > 0);
    const videoSeconds = video && typeof video.seconds === 'number' && Number.isFinite(video.seconds) ? video.seconds : null;
    const hasValidVideo = hasVideoPath && videoSeconds !== null && videoSeconds > 0 && videoSeconds <= 120;
    const hasVideoNaReason = typeof r.videoNotApplicableReason === 'string' && r.videoNotApplicableReason.trim().length > 0;
    if (!hasValidVideo && !hasVideoNaReason) {
      if (hasVideoPath && videoSeconds !== null && videoSeconds > 120) {
        return `Blocked: UI verification receipt ${receiptPath} video is ${videoSeconds}s (must be <= 120s; split into <=2m chapters) or set videoNotApplicableReason.`;
      }
      return `Blocked: UI verification receipt ${receiptPath} requires a video proof (0 < seconds <= 120) or an explicit videoNotApplicableReason.`;
    }
  }
  return undefined;
}

export function checkPrReadyCommand(
  command: string,
  cwd: string,
  deps: PrReadyDeps = {}
): { deny?: string } {
  return checkPrReadyInContext(command, cwd || process.cwd(), false, deps);
}

function checkPrReadyInContext(
  command: string,
  baseCwd: string,
  initialUnknown: boolean,
  deps: PrReadyDeps
): { deny?: string } {
  const resolvePrInfo = deps.resolvePrInfo ?? defaultResolvePrInfo;
  const isPidAlive = deps.isPidAlive ?? defaultIsPidAlive;
  const home = deps.homeDir ?? homedir();
  const receiptsDir = deps.receiptsDir ?? defaultReceiptsDir(home);
  const dirStack: Array<{ dir: string; unknown: boolean }> = [{ dir: baseCwd, unknown: initialUnknown }];

  for (const pipeline of parseShellPipelines(command)) {
    while (dirStack.length > pipeline.subshellDepth + 1) dirStack.pop();
    while (dirStack.length < pipeline.subshellDepth + 1) {
      dirStack.push({ ...dirStack[dirStack.length - 1] });
    }
    const state = dirStack[pipeline.subshellDepth];

    for (const stage of pipeline.stages) {
      let stageDir = state.dir;
      let stageUnknown = state.unknown;
      if (stage.chdir) {
        if (DYNAMIC_DIR_RE.test(stage.chdir)) {
          stageUnknown = true;
        } else {
          const expandedChdir = expandHome(stage.chdir);
          stageDir = isAbsolute(expandedChdir) ? resolve(expandedChdir) : resolve(stageDir, expandedChdir);
          if (isAbsolute(expandedChdir)) stageUnknown = false;
        }
      }

      for (const nested of stage.nestedCommands) {
        const nestedRes = checkPrReadyInContext(nested, stageDir, stageUnknown, deps);
        if (nestedRes.deny) return nestedRes;
      }

      const cmdBase = basename(stage.cmd);
      if (stage.cmd === 'cd') {
        const target = stage.args.find((a) => !['-L', '-P', '-e', '-@', '--'].includes(a));
        if (!target) {
          state.dir = home;
          state.unknown = false;
        } else if (target === '-' || DYNAMIC_DIR_RE.test(target)) {
          state.unknown = true;
        } else {
          const expanded = expandHome(target);
          state.dir = isAbsolute(expanded) ? resolve(expanded) : resolve(state.dir, expanded);
          if (isAbsolute(expanded)) state.unknown = false;
        }
        continue;
      }
      if (cmdBase === 'eval' && stage.args.length > 0) {
        const res = checkPrReadyInContext(stage.args.join(' '), stageDir, stageUnknown, deps);
        if (res.deny) return res;
        continue;
      }
      if (/^(?:ba?sh|z?sh|dash)$/.test(cmdBase)) {
        const cIdx = stage.args.findIndex((a) => /^-[^-]*c/.test(a));
        if (cIdx >= 0 && stage.args[cIdx + 1]) {
          const res = checkPrReadyInContext(stage.args[cIdx + 1], stageDir, stageUnknown, deps);
          if (res.deny) return res;
        }
        if (stage.stdin.trim()) {
          const res = checkPrReadyInContext(stage.stdin, stageDir, stageUnknown, deps);
          if (res.deny) return res;
        }
        continue;
      }

      const call = parsePrReadyStage(stage);
      if (!call) continue;
      if (call.undo) continue;

      if (stageUnknown && (!call.prArg || !call.repoFlag)) {
        return {
          deny: 'Blocked: cannot determine effective working directory for `gh pr ready` after dynamic `cd`/`env -C`. Pass `-R <owner/repo>` and a PR number or run from a concrete worktree path.'
        };
      }

      const prInfo = resolvePrInfo({
        prArg: call.prArg,
        repoFlag: call.repoFlag,
        hostnameFlag: call.hostnameFlag,
        cwd: stageDir,
        env: call.env
      });
      if (!prInfo || !SHA40_RE.test(prInfo.headRefOid)) {
        return {
          deny: 'Blocked: could not resolve PR headRefOid via `gh pr view` to validate the verification receipt before `gh pr ready`.'
        };
      }

      const receiptPath = join(receiptsDir, `${prInfo.headRefOid}.json`);
      if (!existsSync(receiptPath)) {
        return {
          deny: `Blocked: missing verification receipt ${receiptPath} for PR head ${prInfo.headRefOid}. Complete independent Pro verification before marking PR ready.`
        };
      }

      let receipt: unknown;
      try {
        receipt = JSON.parse(readFileSync(receiptPath, 'utf8'));
      } catch {
        return {
          deny: `Blocked: invalid JSON in verification receipt ${receiptPath}.`
        };
      }

      const invalidReason = validateVerifyReceipt(receipt, prInfo.headRefOid, prInfo.files, receiptPath);
      if (invalidReason) return { deny: invalidReason };

      const liveBench = findLiveBenchPids(prInfo.headRefName, home, isPidAlive);
      if (liveBench) {
        return {
          deny: `Blocked: live bench processes (${liveBench.livePids.join(', ')}) found in ${liveBench.pidsFile}. Run scripts/bench.sh down before marking PR ready.`
        };
      }
    }
  }

  return {};
}

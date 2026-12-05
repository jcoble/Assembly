#!/usr/bin/env node
// Antigravity PreToolUse safety hook (.agents/hooks.json): enforces Assembly's brain/ stranded-doc ban,
// locked-path approvals (scripts/locked-paths.txt + .pinned-approvals), merge guard (-C/cd aware),
// --no-verify ban, command-anchored hygiene bans, gh pr ready verification receipt gate, live
// ~/assembly-dotnet protection, worktree safety, and Notion Tasks DB validation.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { basename, dirname, isAbsolute, join, matchesGlob, relative, sep } from 'node:path';
import { pathToFileURL } from 'node:url';
import { blockedInContext } from './merge-guard.ts';
import { checkPrReadyCommand, type PrReadyDeps } from './agy-pr-ready-guard.ts';
import { checkNotionMcpTool } from './agy-notion-guard.ts';
import { expandHome, parseShellPipelines, type ShellPipeline, type ShellStage } from './agy-shell-parse.ts';
import { checkDataCommand, DATA_DENY } from '../agent-runbook/data-guard.ts';
import { checkWorktreeCommand, canonical } from '../agent-runbook/guard.ts';

export interface PreToolUsePayload {
  conversationId?: string;
  workspacePaths?: string[];
  toolCall?: {
    id?: string;
    name?: string;
    args?: Record<string, unknown>;
  };
  cwd?: string;
}

export interface PreToolUseDecision {
  decision: 'allow' | 'deny' | 'ask' | 'force_ask';
  reason?: string;
}

export interface EvaluatePreToolOptions {
  stateDir?: string;
  prReadyDeps?: PrReadyDeps;
}

const FILE_TOOLS = new Set([
  'edit_file',
  'write_file',
  'replace_file_content',
  'multi_replace_file_content',
  'write_to_file'
]);
const MCP_TOOLS = new Set(['call_mcp_tool', 'mcp_tool']);
const PROTECTED_HOOK_CONFIGS = new Set(['.agents/hooks.json', '.claude/settings.json']);
const APPROVAL_WHO = '(by:jesse|by:move-thread [^ ].*)$';
const STRANDED_BRAIN_DOC_RE = /\/brain\/[^/]+\/(?!scratch\/).*(?:spec|matrix|master[-_ ]?plan|design[-_ ]?doc).*\.md$/i;
const LIVE_WORKBOX_HOST_RE = /^(?:[^@\s/:]+@)?(?:workbox|agent-workbox)$/i;
const AGENTS_JSON_PATH_RE = /(?:^|[/\\])agents\.json$/i;
const PYTHON_WRITE_RE = /\b(?:write|write_text|write_bytes|dump|unlink|replace|rename)\b|open\s*\([^)]*,\s*['"][wa]|mode\s*=\s*['"][wa]/i;

function git(cwd: string, args: string[], input?: string): string | null {
  try {
    return execFileSync('git', ['-C', cwd, ...args], {
      input,
      encoding: 'utf8',
      stdio: ['pipe', 'pipe', 'ignore']
    });
  } catch {
    return null;
  }
}

function escapeRegex(value: string): string {
  return value.replace(/[.[\*^$+?(){}|/\\]/g, '\\$&');
}

function insideLiveData(filePath: string): boolean {
  const liveRoot = canonical(join(homedir(), 'assembly-dotnet'));
  const target = canonical(expandHome(filePath));
  const rel = relative(liveRoot, target);
  return rel === '' || (!rel.startsWith('..') && !isAbsolute(rel));
}

function isAssemblyCheckoutPath(dir: string): boolean {
  if (!dir) return false;
  const normalized = dir.replace(/\\/g, '/');
  if (/(?:^|\/)(?:Assembly|assembly-worktrees)(?:\/|$)/i.test(normalized)) return true;
  if (!existsSync(dir)) return false;
  if (existsSync(join(dir, 'dotnet/Assembly.slnx')) || existsSync(join(dir, 'scripts/hooks/agy-pre-tool.ts'))) {
    return true;
  }
  const top = git(dir, ['rev-parse', '--show-toplevel'])?.trim();
  if (!top) return false;
  return (
    /(?:^|\/)Assembly(?:\/|$)/i.test(top.replace(/\\/g, '/')) ||
    existsSync(join(top, 'dotnet/Assembly.slnx')) ||
    existsSync(join(top, 'scripts/hooks/agy-pre-tool.ts'))
  );
}

function isAssemblyContext(cwd: string, workspacePaths?: string[]): boolean {
  const candidates = [cwd, ...(workspacePaths ?? [])].filter(Boolean);
  return candidates.some(isAssemblyCheckoutPath);
}

function repoRootFor(filePath: string): string | null {
  let dir = dirname(canonical(expandHome(filePath)));
  while (!existsSync(dir)) {
    const parent = dirname(dir);
    if (parent === dir) return null;
    dir = parent;
  }
  const top = git(dir, ['rev-parse', '--show-toplevel'])?.trim();
  return top ? canonical(top) : null;
}

function lockedGlobs(top: string): string[] {
  const base = git(top, ['show', 'origin/main:scripts/locked-paths.txt']) ?? '';
  const localPath = join(top, 'scripts/locked-paths.txt');
  const local = existsSync(localPath) ? readFileSync(localPath, 'utf8') : '';
  const seen = new Set<string>();
  for (const line of `${base}\n${local}`.split('\n')) {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith('#')) continue;
    seen.add(trimmed);
  }
  return [...seen];
}

function computeNextContent(
  toolName: string,
  args: Record<string, unknown>,
  filePath: string
): string | null {
  const cur = existsSync(filePath) ? readFileSync(filePath, 'utf8') : '';
  if (toolName === 'write_file' || toolName === 'write_to_file') {
    const content = args.Content ?? args.CodeContent;
    if (typeof content !== 'string') return null;
    return args.Append === true ? cur + content : content;
  }
  if (toolName === 'edit_file') {
    const target = args.Target;
    const replacement = args.Replacement;
    if (typeof target !== 'string' || target.length === 0 || typeof replacement !== 'string') return null;
    if (!cur.includes(target)) return null;
    return cur.split(target).join(replacement);
  }
  if (toolName === 'replace_file_content') {
    const target = args.TargetContent;
    const replacement = args.ReplacementContent;
    if (typeof target !== 'string' || target.length === 0 || typeof replacement !== 'string') return null;
    if (!cur.includes(target)) return null;
    return args.AllowMultiple === true ? cur.split(target).join(replacement) : cur.replace(target, replacement);
  }
  return null;
}

function checkFileTool(
  toolName: string,
  args: Record<string, unknown>,
  cwd: string,
  workspacePaths?: string[]
): PreToolUseDecision {
  const rawPath = args.Path ?? args.TargetFile ?? args.file_path ?? args.path;
  if (typeof rawPath !== 'string' || rawPath.length === 0) {
    return { decision: 'deny', reason: `Pinned guard could not read target file path for ${toolName}.` };
  }
  const normalizedPath = expandHome(rawPath).replace(/\\/g, '/');
  if (STRANDED_BRAIN_DOC_RE.test(normalizedPath) && isAssemblyContext(cwd, workspacePaths)) {
    return {
      decision: 'deny',
      reason:
        'Blocked: Notion is the sole source of truth for Assembly specs, matrices, master plans, and design docs. Write them directly to the Notion task page instead of stranding them under brain/ (only scratch files belong in brain/<id>/scratch/).'
    };
  }
  if (insideLiveData(rawPath)) {
    return { decision: 'deny', reason: DATA_DENY };
  }
  const top = repoRootFor(rawPath);
  if (!top) return { decision: 'allow' };

  const rel = relative(top, canonical(expandHome(rawPath))).split(sep).join('/');
  if (rel.startsWith('..') || isAbsolute(rel)) return { decision: 'allow' };

  const matchedGlob = PROTECTED_HOOK_CONFIGS.has(rel)
    ? rel
    : lockedGlobs(top).find((glob) => matchesGlob(rel, glob));
  if (!matchedGlob) return { decision: 'allow' };

  if (git(top, ['rev-parse', '-q', '--verify', 'origin/main']) === null) {
    return { decision: 'deny', reason: `Pinned guard: no origin/main in ${top} to verify locked path ${rel}.` };
  }
  // A brand-new locked path not yet on origin/main may be authored on its branch until it lands.
  if (git(top, ['cat-file', '-e', `origin/main:${rel}`]) === null) {
    return { decision: 'allow' };
  }

  const next = computeNextContent(toolName, args, expandHome(rawPath));
  if (next === null) {
    return {
      decision: 'deny',
      reason: `${rel} is locked (${matchedGlob}): could not compute resulting content to check .pinned-approvals.`
    };
  }
  const blobId = git(top, ['hash-object', '--stdin'], next)?.trim();
  const approvalsPath = join(top, '.pinned-approvals');
  const approvals = existsSync(approvalsPath) ? readFileSync(approvalsPath, 'utf8') : '';
  const approved =
    Boolean(blobId) &&
    new RegExp(`^${blobId} ${escapeRegex(rel)} ${APPROVAL_WHO}`, 'm').test(approvals);

  if (!approved) {
    return {
      decision: 'deny',
      reason: `${rel} is locked (${matchedGlob} in scripts/locked-paths.txt): changing it needs an OK line for its new content in .pinned-approvals from Jesse (AGENTS.md, "Who may OK"). Stop and ask.`
    };
  }
  return { decision: 'allow' };
}

function checkSshLiveHost(args: string[]): boolean {
  const valueFlags = new Set(['-B', '-b', '-c', '-D', '-E', '-e', '-F', '-I', '-i', '-J', '-L', '-l', '-m', '-O', '-o', '-p', '-Q', '-R', '-S', '-W', '-w']);
  let i = 0;
  for (; i < args.length && args[i].startsWith('-'); i++) {
    const opt = args[i];
    if (opt === '--') { i++; break; }
    if (opt === '-J') {
      const jump = args[++i] ?? '';
      if (jump.split(',').some((hop) => LIVE_WORKBOX_HOST_RE.test(hop.trim().replace(/:\d+$/, '')))) return true;
      continue;
    }
    if (opt.startsWith('-J') && opt.length > 2) {
      if (opt.slice(2).split(',').some((hop) => LIVE_WORKBOX_HOST_RE.test(hop.trim().replace(/:\d+$/, '')))) return true;
      continue;
    }
    if (valueFlags.has(opt)) i++;
  }
  const host = args[i] ?? '';
  return LIVE_WORKBOX_HOST_RE.test(host);
}

function checkScpOrRsyncLiveHost(cmdBase: string, args: string[]): boolean {
  const scpVal = new Set(['-c', '-F', '-i', '-J', '-l', '-o', '-P', '-S']);
  const rsyncVal = new Set(['-e', '-f', '-T', '-B', '-M', '-@', '--rsh', '--exclude', '--include', '--exclude-from', '--include-from', '--filter', '--log-file', '--port', '--timeout', '--chmod', '--chown', '--compare-dest', '--copy-dest', '--link-dest']);
  const valFlags = cmdBase === 'scp' ? scpVal : rsyncVal;
  let ended = false;
  for (let i = 0; i < args.length; i++) {
    const arg = args[i];
    if (!ended && arg === '--') { ended = true; continue; }
    if (!ended && arg.startsWith('-')) {
      if (arg === '-J') {
        const jump = args[++i] ?? '';
        if (jump.split(',').some((hop) => LIVE_WORKBOX_HOST_RE.test(hop.trim().replace(/:\d+$/, '')))) return true;
        continue;
      }
      if (valFlags.has(arg)) i++;
      continue;
    }
    const rsyncUrl = /^rsync:\/\/([^/\s:]+)/i.exec(arg);
    if (rsyncUrl && LIVE_WORKBOX_HOST_RE.test(rsyncUrl[1])) return true;
    const colon = /^([^/\s:]+):/.exec(arg);
    if (colon && LIVE_WORKBOX_HOST_RE.test(colon[1])) return true;
  }
  return false;
}

function stageInvokesKill(stage: ShellStage): boolean {
  const base = basename(stage.cmd);
  if (base === 'kill') return true;
  if (base === 'xargs') {
    for (let i = 0; i < stage.args.length; i++) {
      const arg = stage.args[i];
      if (arg === '--') { return basename(stage.args[i + 1] ?? '') === 'kill'; }
      if (arg.startsWith('-')) {
        if (['-I', '-L', '-n', '-P', '-s', '-E', '-d', '-a'].includes(arg)) i++;
        continue;
      }
      return basename(arg) === 'kill';
    }
  }
  return false;
}

function checkStageHygiene(stage: ShellStage): string | undefined {
  for (const nested of stage.nestedCommands) {
    const nestedReason = checkShellHygiene(nested);
    if (nestedReason) return nestedReason;
  }

  for (const redir of stage.redirects) {
    if (redir.isWrite && AGENTS_JSON_PATH_RE.test(expandHome(redir.target))) {
      return 'Blocked: never write agents.json directly via shell redirection; use dotnet/scripts/agents-file.sh.';
    }
  }

  const base = basename(stage.cmd);
  if (!base) return undefined;

  if (base === 'eval' && stage.args.length > 0) {
    return checkShellHygiene(stage.args.join(' '));
  }
  if (/^(?:ba?sh|z?sh|dash)$/.test(base)) {
    const cIdx = stage.args.findIndex((a) => /^-[^-]*c/.test(a));
    if (cIdx >= 0 && stage.args[cIdx + 1]) {
      const reason = checkShellHygiene(stage.args[cIdx + 1]);
      if (reason) return reason;
    }
    if (stage.stdin.trim()) {
      const reason = checkShellHygiene(stage.stdin);
      if (reason) return reason;
    }
  }

  if (base === 'pkill') {
    for (const a of stage.args) {
      if (a === '--') break;
      if (a === '-f' || a === '--full' || (/^-[A-Za-z0-9]+$/.test(a) && a.includes('f'))) {
        return 'Blocked: never kill processes by name (`pkill -f`). Track and stop only saved PIDs.';
      }
    }
  }

  if (base === 'kill' && stage.nestedCommands.some((c) => parseShellPipelines(c).some((p) => p.stages.some((s) => basename(s.cmd) === 'pgrep')))) {
    return 'Blocked: never kill processes by name (`kill $(pgrep ...)`). Track and stop only saved PIDs.';
  }

  if (base === 'git') {
    const gitValueFlags = new Set(['-C', '-c', '--git-dir', '--work-tree', '--namespace', '--config-env']);
    let i = 0;
    while (i < stage.args.length && stage.args[i].startsWith('-')) {
      const opt = stage.args[i++];
      if (opt === '--') break;
      if (gitValueFlags.has(opt)) i++;
    }
    const sub = stage.args[i];
    const subArgs = stage.args.slice(i + 1);
    if ((sub === 'commit' || sub === 'push') && subArgs.includes('--no-verify')) {
      return 'Blocked: --no-verify bypasses git hooks (scripts/AGENTS.md). Never commit or push with --no-verify.';
    }
    if (sub === 'reset' && subArgs.includes('--hard')) {
      return 'Blocked: never run `git reset --hard`. Use `git stash push -m`, `git restore`, or `git reset --soft HEAD~1`.';
    }
  }

  if (base === 'dotnet' && stage.args.some((a) => /(?:^|[/\\])Assembly\.Remote\.dll$/i.test(a))) {
    return 'Blocked: never run loose `dotnet ... Assembly.Remote.dll`; use the managed lane/systemd harness (`dotnet/scripts/workbox.sh`).';
  }

  if (base === 'tee' && stage.args.some((a) => !a.startsWith('-') && AGENTS_JSON_PATH_RE.test(expandHome(a)))) {
    return 'Blocked: never edit agents.json directly with `tee`; use dotnet/scripts/agents-file.sh.';
  }
  if (base === 'sed') {
    let inPlace = false;
    for (const a of stage.args) {
      if (a === '--') break;
      if (a === '--in-place' || a.startsWith('--in-place=') || /^-[A-Za-z]*i/.test(a)) {
        inPlace = true;
        break;
      }
    }
    if (inPlace && stage.args.some((a) => AGENTS_JSON_PATH_RE.test(expandHome(a)))) {
      return 'Blocked: never edit agents.json directly with `sed -i`; use dotnet/scripts/agents-file.sh.';
    }
  }
  if (/^python[\d.]*$/i.test(base)) {
    const body = stage.args.join(' ') + '\n' + stage.stdin;
    if (/agents\.json/i.test(body) && PYTHON_WRITE_RE.test(body)) {
      return 'Blocked: never write agents.json directly from Python; use dotnet/scripts/agents-file.sh.';
    }
  }

  if (base === 'ssh' && checkSshLiveHost(stage.args)) {
    return 'Blocked: never SSH to Jesse\'s live `workbox` or `agent-workbox`; remote tests must target `workbox-test` only.';
  }
  if ((base === 'scp' || base === 'rsync') && checkScpOrRsyncLiveHost(base, stage.args)) {
    return `Blocked: never run \`${base}\` against Jesse's live \`workbox\` or \`agent-workbox\`; remote tests must target \`workbox-test\` only.`;
  }

  if (base === 'agy' && stage.args[0] !== 'acp') {
    for (const arg of stage.args) {
      if (arg === '--') break;
      if (
        arg === '-p' ||
        arg === '--print' ||
        arg === '--prompt' ||
        arg.startsWith('--print=') ||
        arg.startsWith('--prompt=') ||
        (/^-[A-Za-z]+$/.test(arg) && arg.includes('p'))
      ) {
        return 'Blocked: headless `agy -p` / `--print` / `--prompt` is banned by owner policy; use ACP or native sub-agents instead.';
      }
    }
  }

  return undefined;
}

function checkPipelineHygiene(pipeline: ShellPipeline): string | undefined {
  let sawPgrep = false;
  for (const stage of pipeline.stages) {
    if (basename(stage.cmd) === 'pgrep') sawPgrep = true;
    else if (sawPgrep && stageInvokesKill(stage)) {
      return 'Blocked: never pipe `pgrep` into `kill`. Track and stop only saved PIDs.';
    }
    const stageReason = checkStageHygiene(stage);
    if (stageReason) return stageReason;
  }
  return undefined;
}

export function checkShellHygiene(command: string): string | undefined {
  let pgrepLoopActive = false;
  for (const pipeline of parseShellPipelines(command)) {
    const reason = checkPipelineHygiene(pipeline);
    if (reason) return reason;

    const stages = pipeline.stages;
    const hasPgrepStage = stages.some((s) => basename(s.cmd) === 'pgrep');
    const hasWhile = stages.some((s) => basename(s.cmd) === 'while');
    const hasForWithPgrep = stages.some(
      (s) =>
        basename(s.cmd) === 'for' &&
        s.nestedCommands.some((c) => parseShellPipelines(c).some((p) => p.stages.some((n) => basename(n.cmd) === 'pgrep')))
    );
    if ((hasPgrepStage && hasWhile) || hasForWithPgrep) pgrepLoopActive = true;
    if (pgrepLoopActive && stages.some(stageInvokesKill)) {
      return 'Blocked: never feed `pgrep` output into `kill`. Track and stop only saved PIDs.';
    }
    if (stages.some((s) => s.words.includes('done'))) pgrepLoopActive = false;
  }
  return undefined;
}

function checkShellTool(
  args: Record<string, unknown>,
  cwd: string,
  options: EvaluatePreToolOptions
): PreToolUseDecision {
  const command = args.CommandLine ?? args.command ?? args.cmd;
  if (typeof command !== 'string') {
    return { decision: 'deny', reason: 'Assembly shell guard could not read CommandLine.' };
  }

  const mergeReason = blockedInContext(command, cwd);
  if (mergeReason) {
    return { decision: 'deny', reason: `Blocked: ${mergeReason}. Owner permission is required for a merge.` };
  }

  const hygieneReason = checkShellHygiene(command);
  if (hygieneReason) {
    return { decision: 'deny', reason: hygieneReason };
  }

  const prReadyCheck = checkPrReadyCommand(command, cwd, options.prReadyDeps);
  if (prReadyCheck.deny) {
    return { decision: 'deny', reason: prReadyCheck.deny };
  }

  const dataCheck = checkDataCommand(command, cwd);
  if (dataCheck.deny) return { decision: 'deny', reason: dataCheck.deny };

  const worktreeCheck = checkWorktreeCommand(command, cwd);
  if (worktreeCheck.deny) return { decision: 'deny', reason: worktreeCheck.deny };

  if (args.BypassSandbox === true) {
    return { decision: 'ask', reason: 'Command requested BypassSandbox; deferring to user approval / Always Allow.' };
  }
  return { decision: 'allow' };
}

export function evaluatePreToolUse(
  payload: PreToolUsePayload,
  options: EvaluatePreToolOptions = {}
): PreToolUseDecision {
  const name = payload.toolCall?.name ?? '';
  const args = payload.toolCall?.args ?? {};
  const cwd = payload.cwd && existsSync(payload.cwd) ? payload.cwd : process.cwd();

  if (FILE_TOOLS.has(name)) return checkFileTool(name, args, cwd, payload.workspacePaths);
  if (name === 'run_command') return checkShellTool(args, cwd, options);
  if (MCP_TOOLS.has(name)) {
    return checkNotionMcpTool(args, {
      conversationId: payload.conversationId,
      stateDir: options.stateDir
    });
  }
  return { decision: 'allow' };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  try {
    const payload = JSON.parse(raw) as PreToolUsePayload;
    process.stdout.write(JSON.stringify(evaluatePreToolUse(payload)) + '\n');
  } catch (error) {
    process.stdout.write(
      JSON.stringify({
        decision: 'deny',
        reason: `Assembly PreToolUse guard could not parse input: ${String(error)}`
      }) + '\n'
    );
  }
}

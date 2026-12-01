#!/usr/bin/env node
// Antigravity PreToolUse safety hook (.agents/hooks.json): enforces Assembly's locked-path approvals
// (scripts/locked-paths.txt + .pinned-approvals), merge guard, --no-verify ban, live ~/assembly-dotnet
// data protection, and worktree safety before edit/write/shell tools run.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, isAbsolute, join, matchesGlob, relative, sep } from 'node:path';
import { pathToFileURL } from 'node:url';
import { blocked as blockedMerge, blockedAgyHeadless } from './merge-guard.ts';
import { checkDataCommand, DATA_DENY } from '../agent-runbook/data-guard.ts';
import { checkWorktreeCommand, canonical } from '../agent-runbook/guard.ts';

export interface PreToolUsePayload {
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

const FILE_TOOLS = new Set([
  'edit_file',
  'write_file',
  'replace_file_content',
  'multi_replace_file_content',
  'write_to_file'
]);

const PROTECTED_HOOK_CONFIGS = new Set(['.agents/hooks.json', '.claude/settings.json']);
const APPROVAL_WHO = '(by:jesse|by:move-thread [^ ].*)$';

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
  const target = canonical(filePath);
  const rel = relative(liveRoot, target);
  return rel === '' || (!rel.startsWith('..') && !isAbsolute(rel));
}

function repoRootFor(filePath: string): string | null {
  let dir = dirname(canonical(filePath));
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

function checkFileTool(toolName: string, args: Record<string, unknown>): PreToolUseDecision {
  const rawPath = args.Path ?? args.TargetFile ?? args.file_path ?? args.path;
  if (typeof rawPath !== 'string' || rawPath.length === 0) {
    return { decision: 'deny', reason: `Pinned guard could not read target file path for ${toolName}.` };
  }
  if (insideLiveData(rawPath)) {
    return { decision: 'deny', reason: DATA_DENY };
  }
  const top = repoRootFor(rawPath);
  if (!top) return { decision: 'allow' };

  const rel = relative(top, canonical(rawPath)).split(sep).join('/');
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

  const next = computeNextContent(toolName, args, rawPath);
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

function checkShellTool(args: Record<string, unknown>, cwd: string): PreToolUseDecision {
  const command = args.CommandLine ?? args.command ?? args.cmd;
  if (typeof command !== 'string') {
    return { decision: 'deny', reason: 'Assembly shell guard could not read CommandLine.' };
  }

  const agyReason = blockedAgyHeadless(command);
  if (agyReason) {
    return { decision: 'deny', reason: `Blocked: ${agyReason}.` };
  }

  const branch = git(cwd, ['branch', '--show-current'])?.trim() ?? '';
  const mergeReason = blockedMerge(command, branch);
  if (mergeReason) {
    return { decision: 'deny', reason: `Blocked: ${mergeReason}. Owner permission is required for a merge.` };
  }

  if (/(?:^|[;&|\n])\s*(?:env\s+)?(?:[A-Za-z_][A-Za-z_0-9]*=\S+\s+)*git(?:\s+(?:-C|-c|--git-dir|--work-tree)(?:=|\s+)\S+)*\s+(?:commit|push)\b[^;&|\n]*\s--no-verify(?:\s|$)/.test(command)) {
    return {
      decision: 'deny',
      reason: 'Blocked: --no-verify bypasses git hooks (scripts/AGENTS.md). Never commit or push with --no-verify.'
    };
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

export function evaluatePreToolUse(payload: PreToolUsePayload): PreToolUseDecision {
  const name = payload.toolCall?.name ?? '';
  const args = payload.toolCall?.args ?? {};
  const cwd = payload.cwd && existsSync(payload.cwd) ? payload.cwd : process.cwd();

  if (FILE_TOOLS.has(name)) return checkFileTool(name, args);
  if (name === 'run_command') return checkShellTool(args, cwd);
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

#!/usr/bin/env node
import { execFileSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { homedir } from 'node:os';
import { basename, isAbsolute, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { expandHome, parseShellPipelines, type ShellStage } from './agy-shell-parse.ts';

export function blocked(command: string, branch: string): string | undefined {
  // Recognize supported command prefixes; never execute the supplied text.
  const anchor = '(?:^|[;&|\\n])\\s*(?:env\\s+)?(?:[A-Za-z_][A-Za-z_0-9]*=\\S+\\s+)*(?:command\\s+)?';
  const gh = 'gh(?:\\s+(?:-R|--repo|--hostname)(?:=|\\s+)\\S+)*\\s+';
  const git = 'git(?:\\s+(?:-C|-c|--git-dir|--work-tree)(?:=|\\s+)\\S+)*\\s+';
  if (new RegExp(anchor + gh + 'api\\b[^;&|\\n]*/pulls/\\d+/merge\\b').test(command)) return 'GitHub REST merge';
  if (new RegExp(anchor + git + 'push\\b[^;&|\\n]*(?:\\s|:)(?:main|master)(?:\\s|$)').test(command)) return 'direct push to the default branch';
  for (const match of command.matchAll(new RegExp(anchor + gh + 'pr\\s+merge\\b[^;&|\\n]*', 'g'))) {
    if (!/(?:^|\s)ALLOW_MERGE=1\s/.test(match[0].slice(0, match[0].search(/\bgh\b/)))) return 'merge without the explicit owner-authorized command';
    if (/\s--(?:auto|squash|rebase)(?:[=\s]|$)/.test(match[0]) || !/\s--merge(?:\s|$)/.test(match[0])) return 'unsupported merge mode';
  }
  const selectedDefault = new RegExp(anchor + git + '(?:switch|checkout)\\s+(?:main|master)\\b').test(command);
  if ((branch === 'main' || branch === 'master' || selectedDefault) && new RegExp(anchor + git + 'merge\\b').test(command)) return 'local merge into the default branch';
  return undefined;
}

const DYNAMIC_RE = /[$`*?{}()]/;
const GIT_VALUE_FLAGS = new Set(['-C', '-c', '--git-dir', '--work-tree', '--namespace', '--config-env', '--super-prefix']);
const GH_VALUE_FLAGS = new Set(['-R', '--repo', '--hostname']);

export function branchForDir(dir: string): string {
  if (!dir || !existsSync(dir)) return '';
  try {
    return execFileSync('git', ['-C', dir, 'branch', '--show-current'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore']
    }).trim();
  } catch {
    return '';
  }
}

interface ParsedGitCommand {
  subcommand: string;
  subArgs: string[];
  targetDir: string;
  targetUnknown: boolean;
}

function parseGitStage(stage: ShellStage, baseDir: string, baseUnknown: boolean): ParsedGitCommand | null {
  if (basename(stage.cmd) !== 'git') return null;
  let dir = baseDir;
  let unknown = baseUnknown;
  if (stage.chdir !== undefined) {
    const expanded = expandHome(stage.chdir);
    if (DYNAMIC_RE.test(expanded)) unknown = true;
    else {
      dir = isAbsolute(expanded) ? resolve(expanded) : resolve(dir, expanded);
      if (isAbsolute(expanded)) unknown = false;
    }
  }
  let i = 0;
  while (i < stage.args.length && stage.args[i].startsWith('-')) {
    const opt = stage.args[i++];
    if (opt === '--') break;
    if (opt === '-C') {
      const next = stage.args[i++] ?? '';
      const expanded = expandHome(next);
      if (!next || DYNAMIC_RE.test(expanded)) unknown = true;
      else {
        dir = isAbsolute(expanded) ? resolve(expanded) : resolve(dir, expanded);
        if (isAbsolute(expanded)) unknown = false;
      }
      continue;
    }
    if (opt.startsWith('-C') && opt.length > 2) {
      const expanded = expandHome(opt.slice(2));
      if (DYNAMIC_RE.test(expanded)) unknown = true;
      else {
        dir = isAbsolute(expanded) ? resolve(expanded) : resolve(dir, expanded);
        if (isAbsolute(expanded)) unknown = false;
      }
      continue;
    }
    if (opt === '--git-dir' || opt === '--work-tree') {
      unknown = true;
      i++;
      continue;
    }
    if (opt.startsWith('--git-dir=') || opt.startsWith('--work-tree=')) {
      unknown = true;
      continue;
    }
    if (GIT_VALUE_FLAGS.has(opt)) {
      i++;
      continue;
    }
  }
  const subcommand = stage.args[i] ?? '';
  const subArgs = subcommand ? stage.args.slice(i + 1) : [];
  return { subcommand, subArgs, targetDir: dir, targetUnknown: unknown };
}

function checkGhStage(stage: ShellStage): string | undefined {
  if (basename(stage.cmd) !== 'gh') return undefined;
  let i = 0;
  while (i < stage.args.length && stage.args[i].startsWith('-')) {
    const opt = stage.args[i++];
    if (GH_VALUE_FLAGS.has(opt)) i++;
  }
  const sub = stage.args[i];
  const rest = stage.args.slice(i + 1);
  if (sub === 'api' && rest.some((arg) => /\/pulls\/\d+\/merge\b/.test(arg))) {
    return 'GitHub REST merge';
  }
  if (sub === 'pr' && rest[0] === 'merge') {
    if (stage.env.ALLOW_MERGE !== '1') return 'merge without the explicit owner-authorized command';
    const mergeArgs = rest.slice(1);
    const hasDisallowed = mergeArgs.some((a) => /^--(?:auto|squash|rebase)(?:=|$)/.test(a));
    const hasMergeFlag = mergeArgs.includes('--merge');
    if (hasDisallowed || !hasMergeFlag) return 'unsupported merge mode';
  }
  return undefined;
}

function defaultBranchArg(args: string[]): boolean {
  for (let i = 0; i < args.length; i++) {
    const arg = args[i];
    if (arg === '--') continue;
    if (arg.startsWith('-')) {
      if (['-c', '-C', '-b', '-B', '--orphan', '-t', '--track'].includes(arg)) i++;
      continue;
    }
    return arg === 'main' || arg === 'master';
  }
  return false;
}

function checkPushToDefault(subArgs: string[]): boolean {
  for (const arg of subArgs) {
    if (arg.startsWith('-')) continue;
    if (/^(?:.*:)?(?:refs\/heads\/)?(?:main|master)$/.test(arg)) return true;
  }
  return false;
}

export function blockedInContext(
  command: string,
  cwd: string,
  resolveBranch: (dir: string) => string = branchForDir
): string | undefined {
  const baseCwd = cwd || process.cwd();
  const cwdBranch = resolveBranch(baseCwd);
  const pipelines = parseShellPipelines(command);
  const dirStack: Array<{ dir: string; unknown: boolean }> = [{ dir: baseCwd, unknown: false }];
  const defaultSelected = new Set<string>();

  for (const pipeline of pipelines) {
    while (dirStack.length > pipeline.subshellDepth + 1) dirStack.pop();
    while (dirStack.length < pipeline.subshellDepth + 1) {
      dirStack.push({ ...dirStack[dirStack.length - 1] });
    }
    const state = dirStack[pipeline.subshellDepth];

    for (const stage of pipeline.stages) {
      for (const nested of stage.nestedCommands) {
        const nestedReason = blockedInContext(nested, state.dir, resolveBranch);
        if (nestedReason) return nestedReason;
      }

      const cmdBase = basename(stage.cmd);
      if (cmdBase === 'eval' && stage.args.length > 0) {
        const reason = blockedInContext(stage.args.join(' '), state.dir, resolveBranch);
        if (reason) return reason;
        continue;
      }
      if (/^(?:ba?sh|z?sh|dash)$/.test(cmdBase)) {
        const fallbackDir = state.unknown ? baseCwd : state.dir;
        const shellDir = stage.chdir && !DYNAMIC_RE.test(stage.chdir)
          ? (isAbsolute(expandHome(stage.chdir)) ? resolve(expandHome(stage.chdir)) : resolve(fallbackDir, expandHome(stage.chdir)))
          : fallbackDir;
        const cIdx = stage.args.findIndex((a) => /^-[^-]*c/.test(a));
        if (cIdx >= 0 && stage.args[cIdx + 1]) {
          const reason = blockedInContext(stage.args[cIdx + 1], shellDir, resolveBranch);
          if (reason) return reason;
        }
        if (stage.stdin.trim()) {
          const reason = blockedInContext(stage.stdin, shellDir, resolveBranch);
          if (reason) return reason;
        }
        continue;
      }

      if (stage.cmd === 'cd') {
        const target = stage.args.find((a) => !['-L', '-P', '-e', '-@', '--'].includes(a));
        if (!target) {
          state.dir = homedir();
          state.unknown = false;
        } else if (target === '-' || DYNAMIC_RE.test(target)) {
          state.unknown = true;
        } else {
          const expanded = expandHome(target);
          state.dir = isAbsolute(expanded) ? resolve(expanded) : resolve(state.dir, expanded);
          if (isAbsolute(expanded)) state.unknown = false;
        }
        continue;
      }

      const ghReason = checkGhStage(stage);
      if (ghReason) return ghReason;

      const parsedGit = parseGitStage(stage, state.dir, state.unknown);
      if (!parsedGit) continue;

      if (parsedGit.subcommand === 'push' && checkPushToDefault(parsedGit.subArgs)) {
        return 'direct push to the default branch';
      }
      if (
        (parsedGit.subcommand === 'switch' || parsedGit.subcommand === 'checkout') &&
        defaultBranchArg(parsedGit.subArgs)
      ) {
        defaultSelected.add(parsedGit.targetUnknown ? '*' : resolve(parsedGit.targetDir));
        continue;
      }
      if (parsedGit.subcommand === 'merge') {
        if (
          defaultSelected.has('*') ||
          (!parsedGit.targetUnknown && defaultSelected.has(resolve(parsedGit.targetDir)))
        ) {
          return 'local merge into the default branch';
        }
        const resolved = parsedGit.targetUnknown ? '' : resolveBranch(parsedGit.targetDir);
        const effectiveBranch = resolved || cwdBranch;
        if (effectiveBranch === 'main' || effectiveBranch === 'master') {
          return 'local merge into the default branch';
        }
      }
    }
  }
  return undefined;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let input = '';
  for await (const chunk of process.stdin) input += chunk;
  try {
    const payload = JSON.parse(input) as {
      cwd?: string;
      tool_input?: { command?: string; cmd?: string };
    };
    const command = payload.tool_input?.command ?? payload.tool_input?.cmd ?? '';
    const cwd = payload.cwd && existsSync(payload.cwd) ? payload.cwd : process.cwd();
    const reason = blockedInContext(command, cwd);
    if (reason) {
      process.stderr.write('Blocked: ' + reason + '. Owner permission is required for a merge.\n');
      process.exitCode = 2;
    }
  } catch (error) {
    process.stderr.write('Merge guard could not validate input: ' + String(error) + '\n');
    process.exitCode = 2;
  }
}

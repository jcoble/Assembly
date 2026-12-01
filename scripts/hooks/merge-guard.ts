#!/usr/bin/env node
import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';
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
/** Strips POSIX shell backslash-newline line continuations without merging escaped trailing backslashes. */
function normalizeShellContinuations(command: string): string {
  return command.replace(/(?<!\\)((?:\\\\)*)\\\r?\n/g, '$1');
}
/** Hard TOS safety guard: blocks headless `agy -p` / `--print` / `--prompt` invocations in any shell command. */
export function blockedAgyHeadless(command: string): string | undefined {
  const normalized = normalizeShellContinuations(command);
  const segmentAnchor = '(?:^|[;&|\\n`$(\\s])(?:env\\s+)?(?:[A-Za-z_][A-Za-z_0-9]*=\\S+\\s+)*(?:command\\s+)?(?:[\\w./~-]+\\/)?agy\\b';
  for (const match of normalized.matchAll(new RegExp(segmentAnchor + '[^;&|\\n)]*', 'g'))) {
    const seg = match[0];
    if (/(?:^|\s)(?:-p|--print|--prompt)(?:\s|=|$)/.test(seg)) {
      return 'headless Antigravity (`agy -p` / `--print`) is forbidden until Google lifts its TOS restriction';
    }
  }
  return undefined;
}
// Outside a repository there's no current branch. Refusing there would lock the shell out of every command, even the cd back.
function currentBranch(): string {
  try {
    return execFileSync('git', ['branch', '--show-current'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  } catch {
    return '';
  }
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let input = ''; for await (const chunk of process.stdin) input += chunk;
  try {
    const payload = JSON.parse(input), command = payload.tool_input?.command ?? payload.tool_input?.cmd ?? '';
    const agyReason = blockedAgyHeadless(command);
    if (agyReason) { process.stderr.write('Blocked: ' + agyReason + '.\n'); process.exitCode = 2; }
    else {
      const reason = blocked(command, currentBranch());
      if (reason) { process.stderr.write('Blocked: ' + reason + '. Owner permission is required for a merge.\n'); process.exitCode = 2; }
    }
  } catch (error) { process.stderr.write('Merge guard could not validate input: ' + String(error) + '\n'); process.exitCode = 2; }
}

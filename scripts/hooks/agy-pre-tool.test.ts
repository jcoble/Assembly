import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { evaluatePreToolUse } from './agy-pre-tool.ts';

function git(cwd: string, ...args: string[]): string {
  return execFileSync('git', ['-C', cwd, ...args], { encoding: 'utf8' }).trim();
}

function makeLockedRepo(): { repo: string; lockedFile: string } {
  const repo = mkdtempSync(join(tmpdir(), 'agy-pre-tool-'));
  git(repo, 'init', '-q', '-b', 'main');
  git(repo, 'config', 'user.name', 'test');
  git(repo, 'config', 'user.email', 'test@example.invalid');
  mkdirSync(join(repo, 'scripts'), { recursive: true });
  mkdirSync(join(repo, 'web/scripts'), { recursive: true });
  writeFileSync(join(repo, 'scripts/locked-paths.txt'), 'web/scripts/guard-frontend.ts\n');
  const lockedFile = join(repo, 'web/scripts/guard-frontend.ts');
  writeFileSync(lockedFile, 'const ok = true;\n');
  git(repo, 'add', '-A');
  git(repo, 'commit', '-qm', 'init');
  const head = git(repo, 'rev-parse', 'HEAD');
  git(repo, 'update-ref', 'refs/remotes/origin/main', head);
  return { repo, lockedFile };
}

test('blocks unapproved edit to locked file and allows approved edit', () => {
  const { repo, lockedFile } = makeLockedRepo();
  try {
    const denied = evaluatePreToolUse({
      cwd: repo,
      toolCall: {
        name: 'edit_file',
        args: { Path: lockedFile, Target: 'true', Replacement: 'false' }
      }
    });
    assert.equal(denied.decision, 'deny');
    assert.match(denied.reason ?? '', /locked/);

    const nextHash = execFileSync('git', ['hash-object', '--stdin'], {
      input: 'const ok = false;\n',
      encoding: 'utf8'
    }).trim();
    writeFileSync(join(repo, '.pinned-approvals'), `${nextHash} web/scripts/guard-frontend.ts by:jesse\n`);

    const allowed = evaluatePreToolUse({
      cwd: repo,
      toolCall: {
        name: 'edit_file',
        args: { Path: lockedFile, Target: 'true', Replacement: 'false' }
      }
    });
    assert.equal(allowed.decision, 'allow');
  } finally {
    rmSync(repo, { recursive: true, force: true });
  }
});

test('blocks writing to ~/assembly-dotnet live data via write_file or run_command', () => {
  const liveFile = join(homedir(), 'assembly-dotnet', 'test.db');
  const editDenied = evaluatePreToolUse({
    toolCall: { name: 'write_file', args: { Path: liveFile, Content: 'bad' } }
  });
  assert.equal(editDenied.decision, 'deny');

  const cmdDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'rm -rf ~/assembly-dotnet/state.db' } }
  });
  assert.equal(cmdDenied.decision, 'deny');
});

test('blocks unauthorized merges, direct pushes to main, and --no-verify', () => {
  const mergeDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'gh pr merge 42 --merge' } }
  });
  assert.equal(mergeDenied.decision, 'deny');

  const pushDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'git push origin main' } }
  });
  assert.equal(pushDenied.decision, 'deny');

  const noVerifyDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'git commit --no-verify -m "skip"' } }
  });
  assert.equal(noVerifyDenied.decision, 'deny');

  const agyHeadlessDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'agy -p "hello"' } }
  });
  assert.equal(agyHeadlessDenied.decision, 'deny');
  assert.match(agyHeadlessDenied.reason ?? '', /Antigravity/);
});

test('blocks headless agy invocations split across shell line continuations', () => {
  const continuedDenied = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'agy \\\n  -p "hello"' } }
  });
  assert.equal(continuedDenied.decision, 'deny');
  assert.match(continuedDenied.reason ?? '', /Antigravity/);

  const separateAllowed = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'agy --version\necho -p' } }
  });
  assert.equal(separateAllowed.decision, 'allow');
});

test('defers safe BypassSandbox commands to ask and allows safe sandboxed commands', () => {
  const askBypass = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'pnpm --dir web check', BypassSandbox: true } }
  });
  assert.equal(askBypass.decision, 'ask');

  const allowSafe = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'pnpm --dir web check', BypassSandbox: false } }
  });
  assert.equal(allowSafe.decision, 'allow');
});

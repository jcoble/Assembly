import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { blocked, blockedInContext } from './merge-guard.ts';
// Command vectors below are inert guard inputs. Nothing executes them.
const command = (...args: string[]) => args.join(' ');
test('owner permission is explicit on the supported merge command', () => {
  assert.ok(blocked(command('gh', 'pr', 'merge', '131', '--merge'), 'cdx/task'));
  assert.equal(blocked(command('ALLOW_MERGE=1', 'gh', 'pr', 'merge', '131', '--merge'), 'cdx/task'), undefined);
  assert.ok(blocked(command('ALLOW_MERGE=1', 'gh', 'pr', 'merge', '131', '--merge', '&&', 'gh', 'pr', 'merge', '132', '--merge'), 'cdx/task'));
  assert.ok(blocked(command('ALLOW_MERGE=1', 'gh', 'api', '-X', 'PUT', 'repos/x/y/pulls/131/merge'), 'cdx/task'));
});
test('default branch writes are refused; ordinary branch commands and documentation remain allowed', () => {
  for (const target of ['HEAD:main', 'main', 'main:main']) assert.ok(blocked(command('git', 'push', 'origin', target), 'cdx/task'));
  assert.ok(blocked(command('git', 'switch', 'main', '&&', 'git', 'merge', 'cdx/task'), 'cdx/task'));
  assert.ok(blocked(command('git', 'merge', 'cdx/task'), 'main'));
  assert.equal(blocked(command('git', 'push', 'origin', 'cdx/task'), 'cdx/task'), undefined);
  assert.equal(blocked(command('echo', '"gh', 'pr', 'merge', 'is owner controlled"'), 'cdx/task'), undefined);
});

test('repository selection and command wrapper preserve permission and merge mode', () => {
  for (const prefix of [['gh', '-R', 'owner/repo'], ['command', 'gh'], ['gh', '--repo=owner/repo']]) {
    assert.ok(blocked(command(...prefix, 'pr', 'merge', '131', '--merge'), 'cdx/task'));
    assert.equal(blocked(command('ALLOW_MERGE=1', ...prefix, 'pr', 'merge', '131', '--merge'), 'cdx/task'), undefined);
    assert.ok(blocked(command('ALLOW_MERGE=1', ...prefix, 'pr', 'merge', '131', '--merge', '--auto'), 'cdx/task'));
  }
  assert.ok(blocked(command('git', '-C', '/owned/repo', 'merge', 'cdx/task'), 'main'));
  assert.equal(blocked(command('command', 'git', '-C', '/owned/repo', 'status'), 'cdx/task'), undefined);
});

const hook = fileURLToPath(new URL('./merge-guard.ts', import.meta.url));
const runHook = (cwd: string, input: string) => spawnSync(process.execPath, [hook], { cwd, input, encoding: 'utf8' });
const asked = (cmd: string) => JSON.stringify({ tool_input: { command: cmd } });

test('a shell outside any repository can still run commands, and merges stay refused there', () => {
  const folder = realpathSync(mkdtempSync(join(tmpdir(), 'merge-guard-')));
  try {
    assert.equal(runHook(folder, asked('ls')).status, 0);
    assert.equal(runHook(folder, asked('cd /some/worktree')).status, 0);
    const merge = runHook(folder, asked(command('gh', 'pr', 'merge', '131', '--merge')));
    assert.equal(merge.status, 2);
    assert.match(merge.stderr, /Blocked/);
    assert.equal(runHook(folder, asked(command('git', 'push', 'origin', 'HEAD:main'))).status, 2);
  } finally {
    rmSync(folder, { recursive: true });
  }
});

test('input the guard cannot read is still refused, inside or outside a repository', () => {
  const folder = realpathSync(mkdtempSync(join(tmpdir(), 'merge-guard-')));
  try {
    assert.equal(runHook(folder, 'not json').status, 2);
  } finally {
    rmSync(folder, { recursive: true });
  }
});

test('blockedInContext resolves -C and cd target branches, fails closed on missing dirs, and guards chained merges', () => {
  const mainDir = realpathSync(mkdtempSync(join(tmpdir(), 'merge-guard-main-')));
  const laneDir = realpathSync(mkdtempSync(join(tmpdir(), 'merge-guard-lane-')));
  const initRepo = (dir: string, branch: string) => {
    spawnSync('git', ['-C', dir, 'init', '-q', '-b', branch], { encoding: 'utf8' });
  };
  try {
    initRepo(mainDir, 'main');
    initRepo(laneDir, 'lane/tsk-1761');

    // From main cwd, targeting a real non-default lane via -C or leading cd is allowed.
    assert.equal(blockedInContext(`git -C '${laneDir}' merge origin/main`, mainDir), undefined);
    assert.equal(blockedInContext(`cd '${laneDir}' && git merge origin/main`, mainDir), undefined);

    // Nonexistent target dir fails closed to cwd's branch (main -> blocked).
    assert.ok(blockedInContext('git -C /nonexistent/worktree-path merge origin/main', mainDir));

    // Chained commands evaluate each git merge segment against its own target dir.
    assert.ok(blockedInContext(`git -C '${laneDir}' status && git -C '${mainDir}' merge foo`, laneDir));
    assert.ok(blockedInContext(`cd '${laneDir}' && git -C '${mainDir}' merge foo`, mainDir));

    // Leaving a subshell restores the outer directory (main -> blocked).
    assert.ok(blockedInContext(`(cd '${laneDir}' && git status) && git merge foo`, mainDir));

    // Switching to main in the lane before merging is blocked.
    assert.ok(blockedInContext(`cd '${laneDir}' && git switch main && git merge foo`, mainDir));

    // CLI invocation also honors -C to a real lane branch while failing closed on main.
    assert.equal(runHook(mainDir, asked(`git -C '${laneDir}' merge origin/main`)).status, 0);
    assert.equal(runHook(laneDir, asked(`git -C '${laneDir}' status && git -C '${mainDir}' merge foo`)).status, 2);

    // Shell heredocs and here-strings are preserved and recursively inspected (PR #242 Codex P1).
    assert.ok(blockedInContext("bash <<'SHELL'\ngh pr merge 123 --merge\nSHELL", laneDir));
    assert.ok(blockedInContext("bash <<'EOF'\ngit merge origin/feature\nEOF", mainDir));
    assert.ok(blockedInContext("sh <<< 'git merge origin/feature'", mainDir));
    assert.equal(blockedInContext(`env -C '${laneDir}' bash <<'EOF'\ngit merge origin/main\nEOF`, mainDir), undefined);
    assert.equal(blockedInContext("bash <<'EOF'\ngit status\nEOF", mainDir), undefined);
  } finally {
    rmSync(mainDir, { recursive: true, force: true });
    rmSync(laneDir, { recursive: true, force: true });
  }
});

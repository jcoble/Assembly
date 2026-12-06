import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { isScannedUiFile, runTerminologyLint, scanSourceText } from './lint-ui-terminology.ts';

function git(cwd: string, ...args: string[]): string {
  return execFileSync('git', ['-C', cwd, ...args], { encoding: 'utf8' }).trim();
}

test('isScannedUiFile scopes to web/src and desktop UI folders and excludes pull requests and tests', () => {
  assert.equal(isScannedUiFile('web/src/pages/agents/ui/AgentsPage.svelte'), true);
  assert.equal(isScannedUiFile('web/src/app/layout/capsuleModel.ts'), true);
  assert.equal(isScannedUiFile('desktop/src/features/board/run_card.rs'), true);
  assert.equal(isScannedUiFile('desktop/src/components/activity/chip.rs'), true);

  assert.equal(isScannedUiFile('web/src/pages/pull-requests/ui/PullRequestSummaryView.svelte'), false);
  assert.equal(isScannedUiFile('desktop/src/features/source_control/pull_requests/pr_view/threads.rs'), false);
  assert.equal(isScannedUiFile('web/src/app/layout/capsuleModel.test.ts'), false);
  assert.equal(isScannedUiFile('desktop/src/features/board/run_card_tests.rs'), false);
  assert.equal(isScannedUiFile('desktop/src/components/notice_strip/tests.rs'), false);
  assert.equal(isScannedUiFile('dotnet/Assembly.Application/Sessions.cs'), false);
});

test('scanSourceText flags user-facing thread copy in Svelte, TS, and Rust while ignoring comments, identifiers, and OS threads', () => {
  const svelte = [
    '<script lang="ts">',
    '  import { threadStore } from "./thread-store";',
    '  // Comment mentioning thread is fine',
    '  const threadId = "thread-row";',
    '  const label = "Start your first thread";',
    '</script>',
    '<!-- HTML comment about threads -->',
    '<div class="thread-list" data-testid="thread-item">',
    '  <span>{threadStore.threadName}</span>',
    '  <button title="Delete thread">New thread</button>',
    '  <p>{empty ? "No threads." : "Ready"}</p>',
    '</div>',
    '<style>.thread-list { color: red; }</style>'
  ].join('\n');
  const svelteHits = scanSourceText('web/src/pages/chat/ChatView.svelte', svelte);
  assert.deepEqual(
    svelteHits.map((h) => h.line),
    [5, 10, 11]
  );

  const ts = [
    '// Existing comment about thread',
    '/* Block comment mentioning threads */',
    'import { something } from "./threads";',
    'const threadCount = 0;',
    'const api = "/api/threads";',
    'const osMsg = "Runs on a background thread";',
    'const title = `Open ${threadCount} threads`;'
  ].join('\n');
  const tsHits = scanSourceText('web/src/app/layout/capsuleModel.ts', ts);
  assert.deepEqual(
    tsHits.map((h) => h.line),
    [7]
  );

  const rust = [
    '//! Doc comment about the main thread.',
    '/// Line doc mentioning thread.',
    '/* nested /* thread */ comment */',
    '#[path = "threads.rs"]',
    'fn render(thread_id: &str) {',
    '    let _ = "runs on the main thread";',
    '    let _ = "pr-thread";',
    '    let _ = "Start a new thread";',
    '    let _ = r#"Archive threads?"#;',
    '}',
    '#[cfg(test)]',
    'mod tests {',
    '    fn ok() { let _ = "Delete thread"; }',
    '}'
  ].join('\n');
  const rsHits = scanSourceText('desktop/src/features/sessions/view.rs', rust);
  assert.deepEqual(
    rsHits.map((h) => h.line),
    [8, 9]
  );
});

test('runTerminologyLint is diff-scoped on LINT_STAGED_ONLY and LINT_BASE, and exits 0 without either', () => {
  const repo = mkdtempSync(join(tmpdir(), 'ui-term-lint-'));
  try {
    git(repo, 'init', '-q', '-b', 'main');
    git(repo, 'config', 'user.name', 'test');
    git(repo, 'config', 'user.email', 'test@example.invalid');
    mkdirSync(join(repo, 'web/src/pages/chat'), { recursive: true });
    mkdirSync(join(repo, 'web/src/pages/pull-requests'), { recursive: true });

    // Pre-existing legacy line on main.
    const chatFile = join(repo, 'web/src/pages/chat/View.svelte');
    writeFileSync(chatFile, '<p>Legacy thread text</p>\n<p>Clean line</p>\n');
    git(repo, 'add', '-A');
    git(repo, 'commit', '-qm', 'base');
    const baseSha = git(repo, 'rev-parse', 'HEAD');

    // Full-tree (neither LINT_BASE nor LINT_STAGED_ONLY) skips cleanly with exit 0.
    const fullTree = runTerminologyLint({ cwd: repo, env: {} });
    assert.equal(fullTree.status, 0);
    assert.equal(fullTree.skipped, true);

    // Adding a clean line while leaving pre-existing legacy line untouched passes staged check.
    writeFileSync(chatFile, '<p>Legacy thread text</p>\n<p>Clean line</p>\n<p>New session</p>\n');
    git(repo, 'add', '-A');
    const cleanStaged = runTerminologyLint({ cwd: repo, env: { LINT_STAGED_ONLY: '1' } });
    assert.equal(cleanStaged.status, 0);
    assert.equal(cleanStaged.hits.length, 0);

    // Adding a PR review thread file is excluded even with "Threads" copy.
    writeFileSync(join(repo, 'web/src/pages/pull-requests/Pr.svelte'), '<h3>Review threads</h3>\n');
    git(repo, 'add', '-A');
    assert.equal(runTerminologyLint({ cwd: repo, env: { LINT_STAGED_ONLY: '1' } }).status, 0);

    // Adding a new user-facing "thread" line fails LINT_STAGED_ONLY=1 AND LINT_BASE=<sha>.
    writeFileSync(chatFile, '<p>Legacy thread text</p>\n<p>Clean line</p>\n<p>Start a thread</p>\n');
    git(repo, 'add', '-A');
    const badStaged = runTerminologyLint({ cwd: repo, env: { LINT_STAGED_ONLY: '1' } });
    assert.equal(badStaged.status, 1);
    assert.equal(badStaged.hits.length, 1);
    assert.equal(badStaged.hits[0].line, 3);

    git(repo, 'commit', '-qm', 'add bad line');
    const badPr = runTerminologyLint({ cwd: repo, env: { LINT_BASE: baseSha } });
    assert.equal(badPr.status, 1);
    assert.equal(badPr.hits.length, 1);
    assert.equal(badPr.hits[0].line, 3);

    // Fixing the new line to "session" passes LINT_BASE=<sha>.
    writeFileSync(chatFile, '<p>Legacy thread text</p>\n<p>Clean line</p>\n<p>Start a session</p>\n');
    git(repo, 'add', '-A');
    git(repo, 'commit', '-qm', 'fix wording');
    const fixedPr = runTerminologyLint({ cwd: repo, env: { LINT_BASE: baseSha } });
    assert.equal(fixedPr.status, 0);
    assert.equal(fixedPr.hits.length, 0);
  } finally {
    rmSync(repo, { recursive: true, force: true });
  }
});

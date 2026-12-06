import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { evaluatePreToolUse } from './agy-pre-tool.ts';
import { readGuardState } from './agy-guard-state.ts';
import type { VerifyReceipt } from './agy-pr-ready-guard.ts';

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

test('blocks stranded specs/plans/matrices in brain/ for Assembly workspaces while allowing brain/*/scratch/', () => {
  const assemblyCwd = '/home/blackcolours/dev/work/Assembly';
  for (const path of [
    '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/spec.md',
    '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/feature_matrix.md',
    '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/master-plan.md',
    '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/design_doc.md'
  ]) {
    const res = evaluatePreToolUse({
      cwd: assemblyCwd,
      workspacePaths: [assemblyCwd],
      toolCall: { name: 'write_file', args: { Path: path, Content: '# Spec' } }
    });
    assert.equal(res.decision, 'deny', path);
    assert.match(res.reason ?? '', /Notion is the sole source of truth/);
  }

  // Scratch docs and unrelated non-Assembly workspaces remain allowed.
  const scratchRes = evaluatePreToolUse({
    cwd: assemblyCwd,
    workspacePaths: [assemblyCwd],
    toolCall: {
      name: 'write_file',
      args: { Path: '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/scratch/spec.md', Content: 'tmp' }
    }
  });
  assert.equal(scratchRes.decision, 'allow');

  const outsideDir = mkdtempSync(join(tmpdir(), 'non-assembly-'));
  try {
    const outsideRes = evaluatePreToolUse({
      cwd: outsideDir,
      workspacePaths: [outsideDir],
      toolCall: {
        name: 'write_file',
        args: { Path: '/home/blackcolours/.gemini/antigravity-cli/brain/abc123/spec.md', Content: 'other' }
      }
    });
    assert.equal(outsideRes.decision, 'allow');
  } finally {
    rmSync(outsideDir, { recursive: true, force: true });
  }
});

test('enforces command-anchored shell hygiene bans without false-triggering on prose or workbox-test', () => {
  const blockedCommands = [
    'pkill -f Assembly.Desktop',
    'pgrep -f dotnet | xargs kill -9',
    'pgrep foo | while read p; do kill $p; done',
    'kill $(pgrep -f assembly)',
    'git reset --hard HEAD~1',
    'dotnet /opt/assembly/Assembly.Remote.dll --port 9000',
    'echo "{}" > ~/.config/assembly/agents.json',
    'echo "{}" | tee /home/u/.config/assembly/agents.json',
    'sed -i "s/a/b/" ~/.config/assembly/agents.json',
    'python3 -c "open(\'agents.json\', \'w\').write(\'{}\')"',
    'ssh workbox "ls"',
    'ssh blackcolours@agent-workbox "uptime"',
    'scp foo.txt workbox:/tmp/',
    'rsync -az ./ agent-workbox:/tmp/out',
    'agy -p "summarize"',
    'agy --print "hello"',
    'agy --prompt=hello'
  ];
  for (const cmd of blockedCommands) {
    const res = evaluatePreToolUse({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } });
    assert.equal(res.decision, 'deny', `expected deny for: ${cmd}`);
  }

  const allowedCommands = [
    'ssh workbox-test "ls"',
    'ssh blackcolours@workbox-test "uptime"',
    'scp foo.txt workbox-test:/tmp/',
    'rsync -az ./ workbox-test:/tmp/out',
    'cat ~/.config/assembly/agents.json',
    'dotnet/scripts/agents-file.sh list',
    'git reset --soft HEAD~1',
    'pgrep -c -f "cargo build"',
    'git commit -m "ban pkill -f\ngit reset --hard\nssh workbox\nagy -p\ngh pr ready"',
    'gh pr comment 42 --body "Never run dotnet Assembly.Remote.dll or edit agents.json via sed -i"',
    'git worktree add /Volumes/Files/assembly-worktrees/tsk-1761 -b lane/tsk-1761'
  ];
  for (const cmd of allowedCommands) {
    const res = evaluatePreToolUse({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } });
    assert.equal(res.decision, 'allow', `expected allow for: ${cmd} (got: ${res.reason})`);
  }

  // Escaping macOS worktree root is still denied.
  const escapeRes = evaluatePreToolUse({
    toolCall: { name: 'run_command', args: { CommandLine: 'git worktree add /Volumes/Files/assembly-worktrees/../escape' } }
  });
  assert.equal(escapeRes.decision, 'deny');
});

test('gates gh pr ready on VerifyReceipt contract, UI proof requirements, and live bench/pids', () => {
  const dir = mkdtempSync(join(tmpdir(), 'agy-pr-ready-'));
  const receiptsDir = join(dir, 'receipts');
  const fakeHome = join(dir, 'home');
  mkdirSync(receiptsDir, { recursive: true });
  mkdirSync(fakeHome, { recursive: true });
  const sha = 'a'.repeat(40);

  const makeReceipt = (overrides: Partial<VerifyReceipt> = {}): VerifyReceipt => ({
    version: 1,
    sha,
    pr: 99,
    task: 'TSK-1761',
    kind: 'ui',
    verdict: 'PASS',
    verifiedAt: '2026-12-04T08:00:00Z',
    verifiedBy: 'pro-verifier',
    providers: [{ provider: 'claude', machine: 'local', state: 'PASS' }],
    blocked: [],
    failed: [],
    screenshots: [{ path: '/tmp/shot.png', description: 'after' }],
    video: { path: '/tmp/proof.mp4', seconds: 45 },
    inspectedByOrchestrator: true,
    ...overrides
  });

  const uiPr = { headRefOid: sha, headRefName: 'lane/tsk-1761', files: ['web/src/App.svelte'] };
  const nonUiPr = { headRefOid: sha, headRefName: 'lane/tsk-1761', files: ['scripts/hooks/agy-pre-tool.ts'] };

  try {
    // --undo is always allowed without a receipt.
    const undoRes = evaluatePreToolUse(
      { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99 --undo' } } },
      { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => { throw new Error('should not call'); } } }
    );
    assert.equal(undoRes.decision, 'allow');

    // Missing receipt -> deny.
    const missing = evaluatePreToolUse(
      { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
      { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => nonUiPr } }
    );
    assert.equal(missing.decision, 'deny');
    assert.match(missing.reason ?? '', /missing verification receipt/);

    // Invalid JSON -> deny.
    writeFileSync(join(receiptsDir, `${sha}.json`), '{bad json');
    assert.equal(
      evaluatePreToolUse(
        { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
        { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => nonUiPr } }
      ).decision,
      'deny'
    );

    // SHA mismatch / FAIL / blocked / failed -> deny.
    for (const bad of [
      makeReceipt({ sha: 'b'.repeat(40) }),
      makeReceipt({ verdict: 'FAIL' }),
      makeReceipt({ blocked: ['workbox-test unreachable'] }),
      makeReceipt({ failed: ['chat send failed'] })
    ]) {
      writeFileSync(join(receiptsDir, `${sha}.json`), JSON.stringify(bad));
      assert.equal(
        evaluatePreToolUse(
          { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
          { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => nonUiPr } }
        ).decision,
        'deny'
      );
    }

    // UI PR rejects non-ui kind, uninspected receipt, missing screenshots, and >120s video.
    for (const badUi of [
      makeReceipt({ kind: 'non-ui' }),
      makeReceipt({ inspectedByOrchestrator: false }),
      makeReceipt({ screenshots: [] }),
      makeReceipt({ video: { path: '/tmp/long.mp4', seconds: 121 } })
    ]) {
      writeFileSync(join(receiptsDir, `${sha}.json`), JSON.stringify(badUi));
      assert.equal(
        evaluatePreToolUse(
          { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
          { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => uiPr } }
        ).decision,
        'deny'
      );
    }

    // UI PR passes with video <= 120s OR explicit videoNotApplicableReason.
    writeFileSync(join(receiptsDir, `${sha}.json`), JSON.stringify(makeReceipt()));
    assert.equal(
      evaluatePreToolUse(
        { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
        { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => uiPr } }
      ).decision,
      'allow'
    );

    writeFileSync(
      join(receiptsDir, `${sha}.json`),
      JSON.stringify(makeReceipt({ video: undefined, videoNotApplicableReason: 'Static copy-only change' }))
    );
    assert.equal(
      evaluatePreToolUse(
        { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
        { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => uiPr } }
      ).decision,
      'allow'
    );

    // Live bench/pids blocks gh pr ready; dead PIDs allow.
    const benchDir = join(fakeHome, 'assembly-dotnet-tsk-1761', 'bench');
    mkdirSync(benchDir, { recursive: true });
    writeFileSync(join(benchDir, 'pids'), 'xvfb=55555\napp=55556\n');
    const liveBench = evaluatePreToolUse(
      { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
      { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => uiPr, isPidAlive: (pid) => pid === 55556 } }
    );
    assert.equal(liveBench.decision, 'deny');
    assert.match(liveBench.reason ?? '', /Run scripts\/bench\.sh down before marking PR ready/);

    const deadBench = evaluatePreToolUse(
      { toolCall: { name: 'run_command', args: { CommandLine: 'gh pr ready 99' } } },
      { prReadyDeps: { receiptsDir, homeDir: fakeHome, resolvePrInfo: () => uiPr, isPidAlive: () => false } }
    );
    assert.equal(deadBench.decision, 'allow');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('validates Notion Tasks DB MCP calls including JSON-encoded arguments and tracks stamp/body state', () => {
  const dir = mkdtempSync(join(tmpdir(), 'agy-notion-guard-'));
  const tasksDbId = '6950f6d3-79d0-4821-b59f-a2a813d43e78';
  const tasksDsId = 'f62084c0-3d33-4560-8fce-de2834807ca3';
  try {
    // Defensively unwrap JSON-encoded ServerName/ToolName/Arguments and deny Status="Todo".
    const todoDenied = evaluatePreToolUse(
      {
        conversationId: 'conv-notion-1',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: '"notion"',
            ToolName: '"API-post-page"',
            Arguments: JSON.stringify({
              parent: { database_id: tasksDbId },
              properties: {
                Name: { title: [{ text: { content: 'My Task' } }] },
                Status: { select: { name: 'Todo' } },
                Project: { relation: [{ id: '409394b0-689d-8197-a38e-fdfb8d400f84' }] }
              }
            })
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(todoDenied.decision, 'deny');
    assert.match(todoDenied.reason ?? '', /To Do/);

    // Deny missing Project relation.
    const noProjectDenied = evaluatePreToolUse(
      {
        conversationId: 'conv-notion-1',
        toolCall: {
          name: 'mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-post-page',
            Arguments: {
              parent: { database_id: tasksDbId },
              properties: {
                Name: { title: [{ text: { content: 'My Task' } }] },
                Status: { select: { name: 'To Do' } }
              }
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(noProjectDenied.decision, 'deny');
    assert.match(noProjectDenied.reason ?? '', /Project/);

    // Deny empty body content on notion-create-pages.
    const emptyContentDenied = evaluatePreToolUse(
      {
        conversationId: 'conv-notion-1',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion_notion',
            ToolName: 'notion-create-pages',
            Arguments: {
              parent: { type: 'data_source_id', data_source_id: tasksDsId },
              pages: [
                {
                  properties: { Name: 'New feature', Status: 'To Do', Project: ['409394b0689d8197a38efdfb8d400f84'] },
                  content: '   '
                }
              ]
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(emptyContentDenied.decision, 'deny');
    assert.match(emptyContentDenied.reason ?? '', /content/);

    // Allow API-post-page with empty children (body populated later via API-update-page-markdown) and record pending state.
    const postAllowed = evaluatePreToolUse(
      {
        conversationId: 'conv-notion-2',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-post-page',
            Arguments: {
              parent: { database_id: tasksDbId },
              properties: {
                Name: { title: [{ text: { content: 'Unstamped title' } }] },
                Status: { select: { name: 'To Do' } },
                Project: { relation: [{ id: '409394b0-689d-8197-a38e-fdfb8d400f84' }] }
              }
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(postAllowed.decision, 'allow');
    const st = readGuardState('conv-notion-2', dir);
    assert.equal(st.pendingTaskStamp, true);
    assert.equal(st.pendingTaskBody, true);

    // notion-update-page with stamped title + content clears both flags.
    evaluatePreToolUse(
      {
        conversationId: 'conv-notion-2',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion_notion',
            ToolName: 'notion-update-page',
            Arguments: {
              page_id: 'abc',
              command: 'update_properties',
              properties: { Name: '[TSK-1761] - Stamped title' }
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(readGuardState('conv-notion-2', dir).pendingTaskStamp, false);
    assert.equal(readGuardState('conv-notion-2', dir).pendingTaskBody, true);

    evaluatePreToolUse(
      {
        conversationId: 'conv-notion-2',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion',
            ToolName: 'API-patch-block-children',
            Arguments: { block_id: 'abc', children: [{ type: 'paragraph' }] }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(readGuardState('conv-notion-2', dir).pendingTaskBody, false);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('handles empty-string Notion title key, denies Status=Todo on updates, and honors shell wrapper/flag boundaries', () => {
  const dir = mkdtempSync(join(tmpdir(), 'agy-review-fixes-'));
  const tasksDsId = 'f62084c0-3d33-4560-8fce-de2834807ca3';
  try {
    // 1. Empty-string "" title key on notion-create-pages + notion-update-page clears pendingTaskStamp.
    const created = evaluatePreToolUse(
      {
        conversationId: 'conv-empty-key',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion_notion',
            ToolName: 'notion-create-pages',
            Arguments: {
              parent: { type: 'data_source_id', data_source_id: tasksDsId },
              pages: [{ properties: { '': 'Unstamped via empty key', Status: 'To Do', Project: ['409394b0689d8197a38efdfb8d400f84'] }, content: 'Body text' }]
            }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(created.decision, 'allow');
    assert.equal(readGuardState('conv-empty-key', dir).pendingTaskStamp, true);

    const stamped = evaluatePreToolUse(
      {
        conversationId: 'conv-empty-key',
        toolCall: {
          name: 'call_mcp_tool',
          args: {
            ServerName: 'notion_notion',
            ToolName: 'notion-update-page',
            Arguments: { page_id: 'p-1', command: 'update_properties', properties: { '': '[TSK-1761] - Stamped via empty key' } }
          }
        }
      },
      { stateDir: dir }
    );
    assert.equal(stamped.decision, 'allow');
    assert.equal(readGuardState('conv-empty-key', dir).pendingTaskStamp, false);

    // 2. Deny Status="Todo" on both API-patch-page and notion-update-page.
    assert.equal(
      evaluatePreToolUse(
        {
          conversationId: 'conv-empty-key',
          toolCall: {
            name: 'call_mcp_tool',
            args: { ServerName: 'notion', ToolName: 'API-patch-page', Arguments: { page_id: 'p-1', properties: { Status: { select: { name: 'Todo' } } } } }
          }
        },
        { stateDir: dir }
      ).decision,
      'deny'
    );
    assert.equal(
      evaluatePreToolUse(
        {
          conversationId: 'conv-empty-key',
          toolCall: {
            name: 'call_mcp_tool',
            args: { ServerName: 'notion_notion', ToolName: 'notion-update-page', Arguments: { page_id: 'p-1', command: 'update_properties', properties: { Status: 'Todo' } } }
          }
        },
        { stateDir: dir }
      ).decision,
      'deny'
    );

    // 3. pkill -- boundary, agy acp + combined -p flags, and command/exec/nohup/setsid wrapper flags.
    for (const cmd of [
      'command -- pkill -f assembly',
      'command -p pkill -f assembly',
      'exec -c -a fake pkill -f assembly',
      'setsid -w -- pkill -f assembly',
      'nohup -- dotnet /opt/Assembly.Remote.dll',
      'agy -pq "headless"',
      'agy -qp "headless"'
    ]) {
      assert.equal(
        evaluatePreToolUse({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } }).decision,
        'deny',
        `expected deny: ${cmd}`
      );
    }
    for (const cmd of ['pkill -- -foo', 'agy acp -p 9000', 'agy -- -p']) {
      assert.equal(
        evaluatePreToolUse({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } }).decision,
        'allow',
        `expected allow: ${cmd}`
      );
    }
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import {
  chmodSync,
  existsSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
  symlinkSync,
  writeFileSync
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { evaluateGlobalGuard } from './agent-kit/hooks/global-guard.ts';
import { syncAgentKit } from './sync-agent-kit.ts';

const SYNC_SCRIPT = fileURLToPath(new URL('./sync-agent-kit.ts', import.meta.url));
const GLOBAL_GUARD_SCRIPT = fileURLToPath(new URL('./agent-kit/hooks/global-guard.ts', import.meta.url));
const KIT_ROOT = fileURLToPath(new URL('./agent-kit', import.meta.url));

function makeTempHome(): string {
  return mkdtempSync(join(tmpdir(), 'sync-agent-kit-'));
}

test('fresh sync populates plugin, codex rules, claude pointer, stays idempotent, and never touches gemini config.json', () => {
  const home = makeTempHome();
  try {
    const first = syncAgentKit({ home });
    assert.ok(first.actions.length > 10, 'expected plugin files, codex rules, and claude pointer to be written');

    const pluginDir = join(home, '.gemini', 'config', 'plugins', 'jcoble-workflow');
    const manifest = JSON.parse(readFileSync(join(pluginDir, 'plugin.json'), 'utf8')) as { name: string };
    assert.equal(manifest.name, 'jcoble-workflow');
    assert.ok(existsSync(join(pluginDir, 'hooks.json')));
    assert.ok(existsSync(join(pluginDir, 'hooks', 'global-guard.ts')));
    assert.ok((statSync(join(pluginDir, 'hooks', 'global-guard.ts')).mode & 0o111) !== 0);

    for (const skill of [
      'capture-task',
      'codebase-design',
      'code-review',
      'diagnosing-bugs',
      'improve-codebase-architecture',
      'prototype',
      'retro',
      'wizard',
      'writing-for-agents'
    ]) {
      assert.ok(existsSync(join(pluginDir, 'skills', skill, 'SKILL.md')), `missing synced skill ${skill}`);
    }

    const codexRules = readFileSync(join(home, '.codex', 'AGENTS.md'), 'utf8');
    assert.match(codexRules, /^<!-- Generated from scripts\/agent-kit\/rules\/AGENTS\.md/);
    assert.ok(codexRules.includes(readFileSync(join(KIT_ROOT, 'rules', 'AGENTS.md'), 'utf8')));

    const claudeMd = readFileSync(join(home, '.claude', 'CLAUDE.md'), 'utf8');
    assert.ok(claudeMd.includes('@../.codex/AGENTS.md'));

    assert.equal(existsSync(join(home, '.gemini', 'config', 'config.json')), false);
    assert.equal(existsSync(join(home, '.claude', 'settings.json')), false);

    // Second run must be a strict no-op (idempotency).
    const mtimeBefore = statSync(join(pluginDir, 'plugin.json')).mtimeMs;
    const second = syncAgentKit({ home });
    assert.equal(second.actions.length, 0);
    assert.ok(second.unchangedCount > 10);
    assert.equal(statSync(join(pluginDir, 'plugin.json')).mtimeMs, mtimeBefore);
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

test('atomic update removes stale plugin entries without touching external targets, sibling plugins, or config.json', () => {
  const home = makeTempHome();
  const externalDir = makeTempHome();
  try {
    const configPath = join(home, '.gemini', 'config', 'config.json');
    const siblingPluginFile = join(home, '.gemini', 'config', 'plugins', 'notion', 'plugin.json');
    const pluginDir = join(home, '.gemini', 'config', 'plugins', 'jcoble-workflow');
    const externalMarker = join(externalDir, 'keep.txt');

    mkdirSync(join(home, '.gemini', 'config', 'plugins', 'notion'), { recursive: true });
    mkdirSync(join(pluginDir, 'stale-dir', 'nested'), { recursive: true });
    writeFileSync(configPath, '{"plugins":{"notion":{"enabled":true}}}\n');
    writeFileSync(siblingPluginFile, '{"name":"notion"}\n');
    writeFileSync(externalMarker, 'do not delete');
    writeFileSync(join(pluginDir, 'plugin.json'), '{"name":"corrupted"}\n');
    writeFileSync(join(pluginDir, 'stale-dir', 'nested', 'old.md'), 'old');
    symlinkSync(externalDir, join(pluginDir, 'stale-link'));

    const summary = syncAgentKit({ home });
    assert.ok(summary.actions.some((a) => a.kind === 'remove' && a.path.endsWith('stale-link')));
    assert.ok(summary.actions.some((a) => a.kind === 'remove' && a.path.endsWith('old.md')));

    assert.equal(existsSync(join(pluginDir, 'stale-dir')), false);
    assert.equal(existsSync(join(pluginDir, 'stale-link')), false);
    assert.equal(readFileSync(externalMarker, 'utf8'), 'do not delete');
    assert.equal(readFileSync(siblingPluginFile, 'utf8'), '{"name":"notion"}\n');
    assert.equal(readFileSync(configPath, 'utf8'), '{"plugins":{"notion":{"enabled":true}}}\n');

    const manifest = JSON.parse(readFileSync(join(pluginDir, 'plugin.json'), 'utf8')) as { name: string };
    assert.equal(manifest.name, 'jcoble-workflow');

    // No temp files left behind.
    const leftoverTmp = readdirSync(pluginDir).filter((name) => name.includes('.tmp.'));
    assert.deepEqual(leftoverTmp, []);
  } finally {
    rmSync(home, { recursive: true, force: true });
    rmSync(externalDir, { recursive: true, force: true });
  }
});

test('disables mattpocock-skills in ~/.claude/settings.json while preserving all other keys, mode, and custom CLAUDE.md lines', () => {
  const home = makeTempHome();
  try {
    mkdirSync(join(home, '.claude'), { recursive: true });
    const settingsPath = join(home, '.claude', 'settings.json');
    const original = {
      permissions: { allow: ['Bash(git fetch *)'], deny: ['Bash(git reset --hard*)'] },
      enabledPlugins: {
        'warp@claude-code-warp': true,
        'mattpocock-skills@claude-plugins-official': true
      },
      theme: 'dark'
    };
    writeFileSync(settingsPath, `${JSON.stringify(original, null, 2)}\n`, { mode: 0o600 });
    chmodSync(settingsPath, 0o600);
    writeFileSync(join(home, '.claude', 'CLAUDE.md'), '# Personal header\n');

    const first = syncAgentKit({ home });
    assert.ok(first.actions.some((a) => a.path === settingsPath));

    const updated = JSON.parse(readFileSync(settingsPath, 'utf8')) as typeof original;
    assert.deepEqual(updated.permissions, original.permissions);
    assert.equal(updated.theme, 'dark');
    assert.equal(updated.enabledPlugins['warp@claude-code-warp'], true);
    assert.equal(updated.enabledPlugins['mattpocock-skills@claude-plugins-official'], false);
    assert.equal(statSync(settingsPath).mode & 0o777, 0o600);

    const claudeMd = readFileSync(join(home, '.claude', 'CLAUDE.md'), 'utf8');
    assert.equal(claudeMd, '# Personal header\n@../.codex/AGENTS.md\n');

    // Re-running does not touch settings.json or CLAUDE.md again.
    const second = syncAgentKit({ home });
    assert.equal(second.actions.length, 0);
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

test('retires obsolete skills, preserves existing skills by default, and prunes global project skills only when flagged', () => {
  const home = makeTempHome();
  try {
    for (const dir of [
      '.agents/skills/orchestrating',
      '.agents/skills/feature-sliced-design',
      '.agents/skills/shadcn-svelte',
      '.agents/skills/assembly-orchestrate',
      '.agents/skills/committee',
      '.claude/skills/capture-task',
      '.claude/skills/handoff',
      '.codex/skills/deploy-staging'
    ]) {
      mkdirSync(join(home, dir), { recursive: true });
      writeFileSync(join(home, dir, 'SKILL.md'), `name: ${dir}\n`);
    }
    symlinkSync('../../.agents/skills/orchestrating', join(home, '.claude/skills/orchestrating'));
    symlinkSync('../../.agents/skills/assembly-orchestrate', join(home, '.claude/skills/assembly-orchestrate'));
    symlinkSync('../../.agents/skills/committee', join(home, '.claude/skills/committee'));

    syncAgentKit({ home });

    // Retired skills removed.
    assert.equal(existsSync(join(home, '.agents/skills/orchestrating')), false);
    assert.throws(() => lstatSync(join(home, '.claude/skills/orchestrating')));
    assert.equal(existsSync(join(home, '.claude/skills/capture-task')), false);

    // Preserved skills intact without --prune-global-project-skills.
    assert.ok(existsSync(join(home, '.agents/skills/feature-sliced-design/SKILL.md')));
    assert.ok(existsSync(join(home, '.agents/skills/shadcn-svelte/SKILL.md')));
    assert.ok(existsSync(join(home, '.agents/skills/assembly-orchestrate/SKILL.md')));
    assert.ok(existsSync(join(home, '.agents/skills/committee/SKILL.md')));
    assert.ok(existsSync(join(home, '.claude/skills/assembly-orchestrate/SKILL.md')));
    assert.ok(existsSync(join(home, '.claude/skills/committee/SKILL.md')));
    assert.ok(existsSync(join(home, '.claude/skills/handoff/SKILL.md')));
    assert.ok(existsSync(join(home, '.codex/skills/deploy-staging/SKILL.md')));

    // Now prune global project skills explicitly.
    const pruned = syncAgentKit({ home, pruneGlobalProjectSkills: true });
    assert.ok(pruned.actions.some((a) => a.path.endsWith('.agents/skills/assembly-orchestrate')));
    assert.ok(pruned.actions.some((a) => a.path.endsWith('.agents/skills/committee')));
    assert.equal(existsSync(join(home, '.agents/skills/assembly-orchestrate')), false);
    assert.equal(existsSync(join(home, '.agents/skills/committee')), false);
    assert.throws(() => lstatSync(join(home, '.claude/skills/assembly-orchestrate')));
    assert.throws(() => lstatSync(join(home, '.claude/skills/committee')));

    // Non-Assembly global skills still preserved.
    assert.ok(existsSync(join(home, '.agents/skills/feature-sliced-design/SKILL.md')));
    assert.ok(existsSync(join(home, '.agents/skills/shadcn-svelte/SKILL.md')));
    assert.ok(existsSync(join(home, '.claude/skills/handoff/SKILL.md')));
    assert.ok(existsSync(join(home, '.codex/skills/deploy-staging/SKILL.md')));
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

test('--dry-run reports planned changes via CLI without mutating any file on disk', () => {
  const home = makeTempHome();
  try {
    mkdirSync(join(home, '.agents/skills/orchestrating'), { recursive: true });
    mkdirSync(join(home, '.claude/skills/capture-task'), { recursive: true });
    const settingsPath = join(home, '.claude/settings.json');
    const settingsContent = '{"enabledPlugins":{"mattpocock-skills@claude-plugins-official":true}}\n';
    writeFileSync(settingsPath, settingsContent);

    const output = execFileSync('node', [SYNC_SCRIPT, '--dry-run', '--home', home], {
      encoding: 'utf8'
    });
    assert.match(output, /\[dry-run\]/);
    assert.match(output, /jcoble-workflow/);

    assert.equal(existsSync(join(home, '.gemini')), false);
    assert.equal(existsSync(join(home, '.codex')), false);
    assert.equal(existsSync(join(home, '.claude/CLAUDE.md')), false);
    assert.ok(existsSync(join(home, '.agents/skills/orchestrating')));
    assert.ok(existsSync(join(home, '.claude/skills/capture-task')));
    assert.equal(readFileSync(settingsPath, 'utf8'), settingsContent);
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

test('global-guard enforces command-anchored git reset --hard, pkill -f, and Notion Status "Todo" without false positives', () => {
  // Denied shell invocations (including wrappers, subshells, and sh -c).
  for (const cmd of [
    'git reset --hard',
    'git -C /tmp/repo reset HEAD~1 --hard',
    'env FOO=1 /usr/bin/git reset --hard origin/main',
    'sh -c "git reset --hard"',
    'echo "$(git reset --hard)"',
    'pkill -f assembly-desktop',
    'pkill -9f node',
    'pkill --full my-server',
    'true && /usr/bin/pkill -ef worker',
    "bash -c 'pkill -fx test'",
    "bash -c -- 'git reset --hard'"
  ]) {
    const res = evaluateGlobalGuard({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } });
    assert.equal(res.decision, 'deny', `expected deny for: ${cmd}`);
  }

  // Safe shell invocations must be allowed.
  for (const cmd of [
    'echo "never run git reset --hard or pkill -f"',
    'grep -rn "pkill -f" scripts/',
    'git commit -m "docs: forbid git reset --hard and pkill -f"',
    'git reset --soft HEAD~1',
    'git reset HEAD -- file.ts',
    'pkill -F /tmp/app.pid',
    'pkill -u fred worker',
    'pkill -SIGFPE worker'
  ]) {
    const res = evaluateGlobalGuard({ toolCall: { name: 'run_command', args: { CommandLine: cmd } } });
    assert.equal(res.decision, 'allow', `expected allow for: ${cmd}`);
  }

  // Notion Status "Todo" denied across call_mcp_tool, mcp_tool, stringified payloads, data.properties, and direct tools.
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'call_mcp_tool',
        args: {
          ServerName: 'notion',
          ToolName: 'API-post-page',
          Arguments: { properties: { Status: { status: { name: 'Todo' } } } }
        }
      }
    }).decision,
    'deny'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'call_mcp_tool',
        args: {
          ServerName: 'notion_notion',
          ToolName: 'notion-create-pages',
          Arguments: { pages: [{ properties: { Status: 'Todo' } }] }
        }
      }
    }).decision,
    'deny'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'mcp_tool',
        args: {
          ServerName: JSON.stringify('notion_notion'),
          ToolName: JSON.stringify('notion-update-page'),
          Arguments: JSON.stringify({ data: { page_id: 'abc', command: 'update_properties', properties: { Status: 'Todo' } } })
        }
      }
    }).decision,
    'deny'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'mcp_tool',
        args: {
          serverName: 'notion_notion',
          toolName: 'notion-create-pages',
          arguments: JSON.stringify({ pages: JSON.stringify([{ properties: { Status: 'todo' } }]) })
        }
      }
    }).decision,
    'deny'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'call_mcp_tool',
        args: {
          ServerName: 'notion',
          ToolName: 'API-patch-page',
          Arguments: { properties: JSON.stringify({ Status: { select: { name: 'todo' } } }) }
        }
      }
    }).decision,
    'deny'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'mcp_tool',
        args: {
          ServerName: 'notion_notion',
          ToolName: 'notion-update-page',
          Arguments: JSON.stringify({ data: { page_id: 'abc', properties: { Status: 'To Do' } } })
        }
      }
    }).decision,
    'allow'
  );
  assert.equal(
    evaluateGlobalGuard({
      toolCall: {
        name: 'mcp__notion__notion-update-page',
        args: { command: 'update_properties', properties: { Status: 'To Do' } }
      }
    }).decision,
    'allow'
  );

  // Standalone CLI invocation works zero-dep from stdin/stdout.
  const cliOut = execFileSync('node', [GLOBAL_GUARD_SCRIPT], {
    input: JSON.stringify({ toolCall: { name: 'run_command', args: { CommandLine: 'pkill -f foo' } } }),
    encoding: 'utf8'
  });
  assert.equal((JSON.parse(cliOut) as { decision: string }).decision, 'deny');
});

test('retiring a skill directory deletes non-secret files and empty subdirs while preserving secret files in place', () => {
  const home = makeTempHome();
  try {
    const captureDir = join(home, '.claude', 'skills', 'capture-task');
    const nestedSecrets = join(captureDir, 'keys');
    const emptySubdir = join(captureDir, 'scripts');
    mkdirSync(nestedSecrets, { recursive: true });
    mkdirSync(emptySubdir, { recursive: true });

    const envPath = join(captureDir, '.env');
    const envBakPath = join(captureDir, '.env.bak-2026-10-06');
    const pemPath = join(nestedSecrets, 'cert.pem');
    const credsPath = join(captureDir, 'credentials.json');
    const skillPath = join(captureDir, 'SKILL.md');
    const helperPath = join(emptySubdir, 'upload-screenshot.sh');

    writeFileSync(envPath, 'NOTION_TOKEN=ntn_secret_value\n');
    writeFileSync(envBakPath, 'NOTION_TOKEN=ntn_backup_value\n');
    writeFileSync(pemPath, '-----BEGIN PRIVATE KEY-----\n');
    writeFileSync(credsPath, '{"token":"secret"}\n');
    writeFileSync(skillPath, '# retired capture-task\n');
    writeFileSync(helperPath, '#!/usr/bin/env bash\n');

    // Dry-run logs PRESERVED secret file lines without deleting anything.
    const dryOut = execFileSync('node', [SYNC_SCRIPT, '--dry-run', '--home', home], { encoding: 'utf8' });
    assert.match(dryOut, /\[dry-run\] PRESERVED secret file: .*\.claude\/skills\/capture-task\/\.env$/m);
    assert.ok(existsSync(skillPath));
    assert.ok(existsSync(envPath));

    // Apply deletes retired skill files + empty subdirs, preserves all secret files untouched.
    const applyOut = execFileSync('node', [SYNC_SCRIPT, '--home', home], { encoding: 'utf8' });
    assert.match(applyOut, /PRESERVED secret file: .*\.claude\/skills\/capture-task\/\.env$/m);
    assert.match(applyOut, /PRESERVED secret file: .*\.claude\/skills\/capture-task\/\.env\.bak-2026-10-06$/m);
    assert.match(applyOut, /PRESERVED secret file: .*\.claude\/skills\/capture-task\/keys\/cert\.pem$/m);
    assert.match(applyOut, /PRESERVED secret file: .*\.claude\/skills\/capture-task\/credentials\.json$/m);

    assert.equal(existsSync(skillPath), false);
    assert.equal(existsSync(helperPath), false);
    assert.equal(existsSync(emptySubdir), false);

    assert.equal(readFileSync(envPath, 'utf8'), 'NOTION_TOKEN=ntn_secret_value\n');
    assert.equal(readFileSync(envBakPath, 'utf8'), 'NOTION_TOKEN=ntn_backup_value\n');
    assert.equal(readFileSync(pemPath, 'utf8'), '-----BEGIN PRIVATE KEY-----\n');
    assert.equal(readFileSync(credsPath, 'utf8'), '{"token":"secret"}\n');

    // Second run is strictly idempotent with 0 actions and still reports preserved secrets.
    const second = syncAgentKit({ home });
    assert.equal(second.actions.length, 0);
    assert.equal(second.preservedSecrets.length, 4);
    assert.equal(readFileSync(envPath, 'utf8'), 'NOTION_TOKEN=ntn_secret_value\n');
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

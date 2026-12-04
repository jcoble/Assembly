// Regression tests for effective-directory PR lookup and heredoc inspection in agy-pr-ready-guard.ts & agy-pre-tool.ts.
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { checkPrReadyCommand, type PrViewInfo } from './agy-pr-ready-guard.ts';
import { checkShellHygiene } from './agy-pre-tool.ts';

function writePassReceipt(receiptsDir: string, sha: string): void {
  writeFileSync(
    join(receiptsDir, `${sha}.json`),
    JSON.stringify({
      version: 1,
      sha,
      kind: 'non-ui',
      verdict: 'PASS',
      verifiedAt: '2026-12-04T00:00:00.000Z',
      verifiedBy: 'Gemini Pro',
      providers: [],
      blocked: [],
      failed: [],
      screenshots: [],
      inspectedByOrchestrator: true
    }),
    'utf8'
  );
}

test('checkPrReadyCommand tracks cd, env -C, subshells, and shell heredocs when resolving PR cwd', () => {
  const base = mkdtempSync(join(tmpdir(), 'pr-ready-cwd-'));
  const receiptsDir = join(base, 'receipts');
  const laneA = join(base, 'lane-a');
  const laneB = join(base, 'lane-b');
  mkdirSync(receiptsDir, { recursive: true });
  mkdirSync(laneA, { recursive: true });
  mkdirSync(laneB, { recursive: true });

  const shaVerified = 'a'.repeat(40);
  const shaUnverified = 'b'.repeat(40);
  writePassReceipt(receiptsDir, shaVerified);

  const seenCwds: string[] = [];
  const resolvePrInfo = (query: { cwd: string }): PrViewInfo | null => {
    seenCwds.push(query.cwd);
    if (query.cwd === laneA) {
      return { headRefOid: shaVerified, headRefName: 'lane/a', files: ['scripts/a.ts'] };
    }
    if (query.cwd === laneB) {
      return { headRefOid: shaUnverified, headRefName: 'lane/b', files: ['scripts/b.ts'] };
    }
    return null;
  };

  try {
    // 1. From verified laneA, `cd laneB && gh pr ready` must resolve laneB (unverified -> DENY).
    const deniedCd = checkPrReadyCommand(`cd '${laneB}' && gh pr ready`, laneA, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.ok(deniedCd.deny?.includes(shaUnverified));
    assert.equal(seenCwds.at(-1), laneB);

    // 2. From unverified laneB, `cd laneA && gh pr ready` resolves laneA (verified -> ALLOW).
    const allowedCd = checkPrReadyCommand(`cd '${laneA}' && gh pr ready`, laneB, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.equal(allowedCd.deny, undefined);
    assert.equal(seenCwds.at(-1), laneA);

    // 3. `env -C laneB gh pr ready` applies stage.chdir (unverified -> DENY).
    const deniedChdir = checkPrReadyCommand(`env -C '${laneB}' gh pr ready`, laneA, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.ok(deniedChdir.deny?.includes(shaUnverified));
    assert.equal(seenCwds.at(-1), laneB);

    // 4. Leaving a subshell restores the outer directory (laneA -> ALLOW).
    const restoredSubshell = checkPrReadyCommand(`(cd '${laneB}' && true) && gh pr ready`, laneA, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.equal(restoredSubshell.deny, undefined);
    assert.equal(seenCwds.at(-1), laneA);

    // 5. Shell heredoc preserves effective directory and inspects embedded `gh pr ready`.
    const deniedHeredoc = checkPrReadyCommand(`cd '${laneB}' && bash <<'EOF'\ngh pr ready\nEOF`, laneA, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.ok(deniedHeredoc.deny?.includes(shaUnverified));
    assert.equal(seenCwds.at(-1), laneB);

    // 6. Dynamic cd fails closed unless both -R and explicit PR arg are provided.
    const deniedDynamic = checkPrReadyCommand('cd "$TARGET_LANE" && gh pr ready', laneA, {
      receiptsDir,
      homeDir: base,
      resolvePrInfo,
      isPidAlive: () => false
    });
    assert.ok(deniedDynamic.deny?.includes('dynamic'));
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

test('checkShellHygiene inspects shell heredocs and here-strings for banned commands', () => {
  assert.ok(checkShellHygiene("bash <<'EOF'\npkill -f assembly\nEOF"));
  assert.ok(checkShellHygiene("sh <<< 'git reset --hard'"));
  assert.equal(checkShellHygiene("bash <<'EOF'\necho hello\nEOF"), undefined);
});

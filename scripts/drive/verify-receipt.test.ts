import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  ackReceipt,
  checkReceipt,
  isValidSha,
  readReceipt,
  receiptPath,
  receiptsDir,
  validateReceipt,
  writeReceipt,
  type VerifyReceipt,
} from './verify-receipt.ts';

const SHA_A = 'a'.repeat(40);
const SHA_B = '0123456789abcdef0123456789abcdef01234567';
const CLI = fileURLToPath(new URL('./verify-receipt.ts', import.meta.url));

function withTempDir<T>(fn: (dir: string) => T): T {
  const dir = mkdtempSync(join(tmpdir(), 'assembly-receipt-test-'));
  try { return fn(dir); }
  finally { rmSync(dir, { recursive: true, force: true }); }
}

test('Kind 1: SHA validation and ASSEMBLY_VERIFY_RECEIPTS_DIR override', () => {
  assert.equal(isValidSha(SHA_A), true);
  assert.equal(isValidSha(SHA_B), true);
  assert.equal(isValidSha('abc1234'), false);
  assert.equal(isValidSha('A'.repeat(40)), false);
  assert.equal(isValidSha(`../${'a'.repeat(37)}`), false);
  assert.throws(() => receiptPath('short'), /Invalid SHA/);

  const customDir = receiptsDir({ ASSEMBLY_VERIFY_RECEIPTS_DIR: '/tmp/custom-receipts' });
  assert.equal(customDir, resolve('/tmp/custom-receipts'));
  assert.equal(receiptPath(SHA_A, customDir), join(resolve('/tmp/custom-receipts'), `${SHA_A}.json`));
});

test('Kind 1: writeReceipt enforces schema, forbids PASS with blocked/failed, and strips self-ack', () => {
  withTempDir(dir => {
    assert.throws(
      () => writeReceipt({ sha: 'bad-sha', kind: 'non-ui', verdict: 'PASS', verifiedBy: 'pro-verifier' }, dir),
      /Invalid receipt sha/,
    );
    assert.throws(
      () => writeReceipt({ sha: SHA_A, kind: 'non-ui', verdict: 'PASS', verifiedBy: 'pro-verifier', blocked: ['workbox-test unreachable'] }, dir),
      /non-empty blocked/,
    );
    assert.throws(
      () => writeReceipt({ sha: SHA_A, kind: 'non-ui', verdict: 'PASS', verifiedBy: 'pro-verifier', failed: ['login broken'] }, dir),
      /non-empty failed/,
    );
    assert.throws(
      () => writeReceipt({
        sha: SHA_A, kind: 'ui', verdict: 'PASS', verifiedBy: 'pro-verifier',
        providers: [{ provider: 'codex', machine: 'workbox-test', state: 'BLOCKED', details: 'OAuth expired' }],
      }, dir),
      /state BLOCKED/,
    );
    assert.throws(
      () => writeReceipt({
        sha: SHA_A, kind: 'ui', verdict: 'PASS', verifiedBy: 'pro-verifier',
        video: { path: '/tmp/v.mp4', seconds: 121 },
      }, dir),
      /video\.seconds must be > 0 and <= 120/,
    );

    // Self-ack in input must be stripped on initial write.
    const malicious = {
      sha: SHA_A, kind: 'non-ui', verdict: 'PASS', verifiedBy: 'pro-verifier',
      inspectedByOrchestrator: true, inspectedAt: new Date().toISOString(), inspectedFiles: ['/tmp/fake.png'],
    } as unknown as Parameters<typeof writeReceipt>[0];
    const { path: written, receipt } = writeReceipt(malicious, dir);
    assert.equal(existsSync(written), true);
    assert.equal(receipt.version, 1);
    assert.equal(receipt.inspectedByOrchestrator, false);
    assert.equal(receipt.inspectedAt, undefined);
    assert.equal(receipt.inspectedFiles, undefined);
    // Atomic write leaves no stray .tmp files behind.
    assert.deepEqual(readdirSync(dir), [`${SHA_A}.json`]);
  });
});

test('Kind 1: ackReceipt validates real screenshot files and checkReceipt gates UI readiness', () => {
  withTempDir(dir => {
    const receipts = join(dir, 'receipts');
    const shot1 = join(dir, 'shot-1.png');
    const subDir = join(dir, 'not-a-file');
    writeFileSync(shot1, 'fake-png-bytes');
    mkdirSync(subDir);

    writeReceipt({
      sha: SHA_B,
      pr: 42,
      task: 'TSK-1761',
      kind: 'ui',
      verdict: 'PASS',
      verifiedBy: 'gemini-3-pro',
      remoteTarget: 'workbox-test',
      providers: [
        { provider: 'claude', machine: 'local', state: 'PASS' },
        { provider: 'codex', machine: 'workbox-test', state: 'PASS' },
      ],
      screenshots: [{ path: shot1, description: 'Main workbench after launch' }],
      video: { path: join(dir, 'highlights.mp4'), seconds: 28, chapters: ['0:00 — 1. Boot'] },
    }, receipts);

    // Before ack: UI check MUST fail.
    const beforeAck = checkReceipt(SHA_B, { ui: true, dir: receipts });
    assert.equal(beforeAck.ok, false);
    assert.ok(beforeAck.reasons.some(r => /not acknowledged by Orchestrator/i.test(r)));

    // Ack refuses nonexistent files or directories without mutating receipt.
    assert.throws(() => ackReceipt(SHA_B, [join(dir, 'missing.png')], receipts), /does not exist/);
    assert.throws(() => ackReceipt(SHA_B, [subDir], receipts), /not a regular file/);
    assert.equal(readReceipt(SHA_B, receipts).inspectedByOrchestrator, false);

    // Valid ack marks inspectedByOrchestrator + inspectedAt + inspectedFiles.
    const acked = ackReceipt(SHA_B, [shot1], receipts);
    assert.equal(acked.receipt.inspectedByOrchestrator, true);
    assert.ok(acked.receipt.inspectedAt);
    assert.deepEqual(acked.receipt.inspectedFiles, [shot1]);

    const afterAck = checkReceipt(SHA_B, { ui: true, dir: receipts });
    assert.equal(afterAck.ok, true);
    assert.deepEqual(afterAck.reasons, []);
  });
});

test('Kind 1: checkReceipt enforces --ui kind mismatch, video/videoNotApplicableReason, SHA tamper, and non-ui PASS', () => {
  withTempDir(dir => {
    // non-ui PASS passes plain check, but fails check --ui.
    writeReceipt({ sha: SHA_A, kind: 'non-ui', verdict: 'PASS', verifiedBy: 'verifier' }, dir);
    assert.equal(checkReceipt(SHA_A, { dir }).ok, true);
    const uiRequired = checkReceipt(SHA_A, { ui: true, dir });
    assert.equal(uiRequired.ok, false);
    assert.ok(uiRequired.reasons.some(r => /UI verification required/.test(r)));

    // UI receipt missing video AND videoNotApplicableReason fails even after ack.
    const shot = join(dir, 'only-shot.png');
    writeFileSync(shot, 'png');
    writeReceipt({
      sha: SHA_B, kind: 'ui', verdict: 'PASS', verifiedBy: 'verifier',
      screenshots: [{ path: shot, description: 'Static docs badge' }],
    }, dir);
    ackReceipt(SHA_B, [shot], dir);
    const missingVid = checkReceipt(SHA_B, { ui: true, dir });
    assert.equal(missingVid.ok, false);
    assert.ok(missingVid.reasons.some(r => /videoNotApplicableReason/.test(r)));

    // Providing videoNotApplicableReason satisfies the video requirement.
    writeReceipt({
      sha: SHA_B, kind: 'ui', verdict: 'PASS', verifiedBy: 'verifier',
      screenshots: [{ path: shot, description: 'Static docs badge' }],
      videoNotApplicableReason: 'Static layout token change with no motion or state transitions',
    }, dir);
    ackReceipt(SHA_B, [shot], dir);
    assert.equal(checkReceipt(SHA_B, { ui: true, dir }).ok, true);

    // Tampered file copied from SHA_A into SHA_B fails SHA check.
    const tampered: VerifyReceipt = { ...readReceipt(SHA_A, dir) };
    writeFileSync(receiptPath(SHA_B, dir), JSON.stringify(tampered));
    const mismatch = checkReceipt(SHA_B, { dir });
    assert.equal(mismatch.ok, false);
    assert.ok(mismatch.reasons.some(r => /SHA mismatch/.test(r)));

    // Direct schema check on FAIL verdict passes validateReceipt, fails checkReceipt.
    const { receipt: failedRec } = writeReceipt({
      sha: SHA_B, kind: 'non-ui', verdict: 'FAIL', verifiedBy: 'verifier', failed: ['Crash on startup'],
    }, dir);
    assert.equal(validateReceipt(failedRec).verdict, 'FAIL');
    const failedCheck = checkReceipt(SHA_B, { dir });
    assert.equal(failedCheck.ok, false);
    assert.ok(failedCheck.reasons.some(r => /Verdict is FAIL/.test(r)));
  });
});

test('Kind 1: verify-receipt CLI end-to-end write -> show -> check (exit 1) -> ack -> check (exit 0)', () => {
  withTempDir(dir => {
    const receipts = join(dir, 'receipts');
    const shot = join(dir, 'desktop.png');
    writeFileSync(shot, 'png');
    const payload = join(dir, 'payload.json');
    writeFileSync(payload, JSON.stringify({
      providers: [{ provider: 'claude', machine: 'local', version: '2.1', state: 'PASS' }],
      screenshots: [{ path: shot, description: 'Verified window' }],
      video: { path: join(dir, 'reel.mp4'), seconds: 45, chapters: ['0:00 — 1. Open'] },
    }));

    const env = { ...process.env, ASSEMBLY_VERIFY_RECEIPTS_DIR: receipts };
    const run = (args: string[]) => spawnSync(process.execPath, [CLI, ...args], { env, encoding: 'utf8' });

    const w = run([
      'write', '--sha', SHA_A, '--kind', 'ui', '--verdict', 'PASS', '--by', 'pro-verifier',
      '--pr', '101', '--task', 'TSK-1761', '--remote', 'workbox-test', '--from-json', payload,
    ]);
    assert.equal(w.status, 0, w.stderr);

    const s = run(['show', SHA_A]);
    assert.equal(s.status, 0, s.stderr);
    const shown = JSON.parse(s.stdout) as VerifyReceipt;
    assert.equal(shown.pr, 101);
    assert.equal(shown.task, 'TSK-1761');
    assert.equal(shown.inspectedByOrchestrator, false);

    const c1 = run(['check', SHA_A, '--ui']);
    assert.equal(c1.status, 1);
    assert.match(c1.stderr, /not acknowledged/i);

    const a = run(['ack', SHA_A, '--files', shot]);
    assert.equal(a.status, 0, a.stderr);

    const c2 = run(['check', SHA_A, '--ui']);
    assert.equal(c2.status, 0, c2.stderr);
    assert.match(c2.stdout, /^OK: receipt /);
  });
});

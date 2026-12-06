#!/usr/bin/env node
// Canonical verification receipt store & CLI (shared contract with agy-pre-tool.ts `gh pr ready` gate).
// Receipts live at ~/assembly-dev/verify-receipts/<sha>.json (overrideable via ASSEMBLY_VERIFY_RECEIPTS_DIR).
//
// Usage:
//   node scripts/drive/verify-receipt.ts write --sha <sha> --kind <ui|non-ui|docs> --verdict <PASS|FAIL|BLOCKED>
//     --by <name> [--pr <n>] [--task TSK-XXXX] [--remote <target>] [--from-json <file>] [--video-na <reason>]
//   node scripts/drive/verify-receipt.ts ack <sha> [--files <png1,png2>]
//   node scripts/drive/verify-receipt.ts show <sha>
//   node scripts/drive/verify-receipt.ts check <sha> [--ui]
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export type ReceiptKind = 'ui' | 'non-ui' | 'docs';
export type ReceiptVerdict = 'PASS' | 'FAIL' | 'BLOCKED';
export type ProviderMachine = 'local' | 'workbox-test';
export type ProviderState = 'PASS' | 'FAIL' | 'BLOCKED' | 'NOT AFFECTED';

export interface VerifyReceipt {
  version: 1;
  sha: string; // exact 40-char git commit SHA
  pr?: number;
  task?: string;
  kind: ReceiptKind;
  verdict: ReceiptVerdict;
  verifiedAt: string;
  verifiedBy: string;
  remoteTarget?: string;
  providers: Array<{
    provider: string;
    machine: ProviderMachine;
    version?: string;
    state: ProviderState;
    details?: string;
  }>;
  blocked: string[];
  failed: string[];
  screenshots: Array<{ path: string; description: string; driveUrl?: string }>;
  video?: { path: string; seconds: number; driveUrl?: string; chapters?: string[] };
  videoNotApplicableReason?: string;
  inspectedByOrchestrator: boolean;
  inspectedAt?: string;
  inspectedFiles?: string[];
}

export type CheckResult = { ok: boolean; reasons: string[]; receipt?: VerifyReceipt };

const SHA_RE = /^[0-9a-f]{40}$/;
const KINDS = new Set<string>(['ui', 'non-ui', 'docs']);
const VERDICTS = new Set<string>(['PASS', 'FAIL', 'BLOCKED']);
const MACHINES = new Set<string>(['local', 'workbox-test']);
const PROVIDER_STATES = new Set<string>(['PASS', 'FAIL', 'BLOCKED', 'NOT AFFECTED']);

const USAGE = [
  'Usage:',
  '  node scripts/drive/verify-receipt.ts write --sha <sha> --kind <ui|non-ui|docs> --verdict <PASS|FAIL|BLOCKED> --by <name> [--pr <n>] [--task TSK-XXXX] [--remote <target>] [--from-json <file>] [--video-na <reason>]',
  '  node scripts/drive/verify-receipt.ts ack <sha> [--files <png1,png2>]',
  '  node scripts/drive/verify-receipt.ts show <sha>',
  '  node scripts/drive/verify-receipt.ts check <sha> [--ui]',
].join('\n');

const nonEmpty = (v: unknown): v is string => typeof v === 'string' && v.trim().length > 0;
const validIso = (v: unknown): v is string => nonEmpty(v) && !Number.isNaN(Date.parse(v));

export function isValidSha(sha: string): boolean {
  return SHA_RE.test(sha);
}

export function receiptsDir(env: NodeJS.ProcessEnv = process.env): string {
  return env.ASSEMBLY_VERIFY_RECEIPTS_DIR?.trim()
    ? resolve(env.ASSEMBLY_VERIFY_RECEIPTS_DIR.trim())
    : join(homedir(), 'assembly-dev', 'verify-receipts');
}

export function receiptPath(sha: string, dir = receiptsDir()): string {
  if (!isValidSha(sha)) throw new Error(`Invalid SHA "${sha}": expected exact 40-character lowercase hex git commit SHA`);
  return join(dir, `${sha}.json`);
}

function atomicWrite(filePath: string, content: string): void {
  mkdirSync(dirname(filePath), { recursive: true });
  const tmp = `${filePath}.tmp.${process.pid}.${randomBytes(4).toString('hex')}`;
  writeFileSync(tmp, content, 'utf8');
  renameSync(tmp, filePath);
}

export function validateReceipt(value: unknown): VerifyReceipt {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('Receipt must be a JSON object');
  const r = value as Record<string, unknown>;
  if (r.version !== 1) throw new Error(`Unsupported receipt version: ${String(r.version)}`);
  if (typeof r.sha !== 'string' || !isValidSha(r.sha)) {
    throw new Error(`Invalid receipt sha "${String(r.sha)}": expected 40-character lowercase hex SHA`);
  }
  if (r.pr !== undefined && (!Number.isSafeInteger(r.pr) || (r.pr as number) <= 0)) {
    throw new Error(`Invalid pr number: ${String(r.pr)}`);
  }
  if (r.task !== undefined && !nonEmpty(r.task)) throw new Error('task must be a non-empty string when provided');
  if (typeof r.kind !== 'string' || !KINDS.has(r.kind)) throw new Error(`Invalid kind: ${String(r.kind)}`);
  if (typeof r.verdict !== 'string' || !VERDICTS.has(r.verdict)) throw new Error(`Invalid verdict: ${String(r.verdict)}`);
  if (!validIso(r.verifiedAt)) throw new Error(`Invalid verifiedAt timestamp: ${String(r.verifiedAt)}`);
  if (!nonEmpty(r.verifiedBy)) throw new Error('verifiedBy must be a non-empty string');
  if (r.remoteTarget !== undefined && !nonEmpty(r.remoteTarget)) throw new Error('remoteTarget must be a non-empty string');

  if (!Array.isArray(r.providers)) throw new Error('providers must be an array');
  for (const p of r.providers) {
    if (!p || typeof p !== 'object' || Array.isArray(p)) throw new Error('Malformed provider entry');
    const rec = p as Record<string, unknown>;
    if (!nonEmpty(rec.provider)) throw new Error('provider.provider must be a non-empty string');
    if (typeof rec.machine !== 'string' || !MACHINES.has(rec.machine)) throw new Error(`Invalid provider.machine: ${String(rec.machine)}`);
    if (typeof rec.state !== 'string' || !PROVIDER_STATES.has(rec.state)) throw new Error(`Invalid provider.state: ${String(rec.state)}`);
    if (rec.version !== undefined && !nonEmpty(rec.version)) throw new Error('provider.version must be non-empty when set');
    if (rec.details !== undefined && typeof rec.details !== 'string') throw new Error('provider.details must be a string');
  }

  if (!Array.isArray(r.blocked) || !r.blocked.every(nonEmpty)) throw new Error('blocked must be an array of non-empty strings');
  if (!Array.isArray(r.failed) || !r.failed.every(nonEmpty)) throw new Error('failed must be an array of non-empty strings');

  if (!Array.isArray(r.screenshots)) throw new Error('screenshots must be an array');
  for (const s of r.screenshots) {
    if (!s || typeof s !== 'object' || Array.isArray(s)) throw new Error('Malformed screenshot entry');
    const rec = s as Record<string, unknown>;
    if (!nonEmpty(rec.path) || !nonEmpty(rec.description)) throw new Error('Each screenshot requires non-empty path and description');
    if (rec.driveUrl !== undefined && !nonEmpty(rec.driveUrl)) throw new Error('screenshot.driveUrl must be non-empty when set');
  }

  if (r.video !== undefined) {
    if (!r.video || typeof r.video !== 'object' || Array.isArray(r.video)) throw new Error('Malformed video entry');
    const v = r.video as Record<string, unknown>;
    if (!nonEmpty(v.path)) throw new Error('video.path must be a non-empty string');
    if (typeof v.seconds !== 'number' || !Number.isFinite(v.seconds) || v.seconds <= 0 || v.seconds > 120) {
      throw new Error(`video.seconds must be > 0 and <= 120 (got ${String(v.seconds)})`);
    }
    if (v.driveUrl !== undefined && !nonEmpty(v.driveUrl)) throw new Error('video.driveUrl must be non-empty when set');
    if (v.chapters !== undefined && (!Array.isArray(v.chapters) || !v.chapters.every(nonEmpty))) {
      throw new Error('video.chapters must be an array of non-empty strings');
    }
  }
  if (r.videoNotApplicableReason !== undefined && !nonEmpty(r.videoNotApplicableReason)) {
    throw new Error('videoNotApplicableReason must be a non-empty string when set');
  }
  if (typeof r.inspectedByOrchestrator !== 'boolean') throw new Error('inspectedByOrchestrator must be a boolean');
  if (r.inspectedAt !== undefined && !validIso(r.inspectedAt)) throw new Error(`Invalid inspectedAt: ${String(r.inspectedAt)}`);
  if (r.inspectedFiles !== undefined && (!Array.isArray(r.inspectedFiles) || !r.inspectedFiles.every(nonEmpty))) {
    throw new Error('inspectedFiles must be an array of non-empty strings');
  }

  const receipt = r as unknown as VerifyReceipt;
  if (receipt.verdict === 'PASS') {
    if (receipt.blocked.length > 0) throw new Error('Refusing verdict=PASS with non-empty blocked array');
    if (receipt.failed.length > 0) throw new Error('Refusing verdict=PASS with non-empty failed array');
    const badProvider = receipt.providers.find(p => p.state === 'FAIL' || p.state === 'BLOCKED');
    if (badProvider) {
      throw new Error(`Refusing verdict=PASS with provider ${badProvider.provider} (${badProvider.machine}) in state ${badProvider.state}`);
    }
  }
  return receipt;
}

export type WriteReceiptInput = Partial<Omit<VerifyReceipt, 'version' | 'inspectedByOrchestrator' | 'inspectedAt' | 'inspectedFiles'>> & {
  sha: string;
  kind: ReceiptKind;
  verdict: ReceiptVerdict;
  verifiedBy: string;
};

export function writeReceipt(input: WriteReceiptInput, dir = receiptsDir()): { path: string; receipt: VerifyReceipt } {
  const candidate: Record<string, unknown> = {
    ...input,
    version: 1,
    verifiedAt: input.verifiedAt ?? new Date().toISOString(),
    providers: input.providers ?? [],
    blocked: input.blocked ?? [],
    failed: input.failed ?? [],
    screenshots: input.screenshots ?? [],
    // Only `ack` may set Orchestrator inspection; never trust inspected* fields on initial write.
    inspectedByOrchestrator: false,
  };
  delete candidate.inspectedAt;
  delete candidate.inspectedFiles;

  const receipt = validateReceipt(candidate);
  const dest = receiptPath(receipt.sha, dir);
  atomicWrite(dest, JSON.stringify(receipt, null, 2) + '\n');
  return { path: dest, receipt };
}

export function readReceipt(sha: string, dir = receiptsDir()): VerifyReceipt {
  const dest = receiptPath(sha, dir);
  if (!existsSync(dest)) throw new Error(`No verification receipt found at ${dest}`);
  const parsed = JSON.parse(readFileSync(dest, 'utf8'));
  const receipt = validateReceipt(parsed);
  if (receipt.sha !== sha) throw new Error(`Receipt SHA mismatch: file expects ${sha} but contains ${receipt.sha}`);
  return receipt;
}

export function ackReceipt(sha: string, files?: string[], dir = receiptsDir()): { path: string; receipt: VerifyReceipt } {
  const receipt = readReceipt(sha, dir);
  const targets = files !== undefined ? files : receipt.screenshots.map(s => s.path);
  const validated: string[] = [];
  const seen = new Set<string>();
  for (const rawFile of targets) {
    const trimmed = rawFile.trim();
    if (!trimmed) throw new Error('Empty path in --files');
    const full = resolve(trimmed);
    if (!existsSync(full)) throw new Error(`Inspected screenshot file does not exist: ${trimmed}`);
    if (!statSync(full).isFile()) throw new Error(`Inspected screenshot path is not a regular file: ${trimmed}`);
    if (!seen.has(full)) { seen.add(full); validated.push(full); }
  }

  const updated: VerifyReceipt = {
    ...receipt,
    inspectedByOrchestrator: true,
    inspectedAt: new Date().toISOString(),
    inspectedFiles: validated,
  };
  validateReceipt(updated);
  const dest = receiptPath(sha, dir);
  atomicWrite(dest, JSON.stringify(updated, null, 2) + '\n');
  return { path: dest, receipt: updated };
}

export function checkReceipt(sha: string, opts: { ui?: boolean; dir?: string } = {}): CheckResult {
  const reasons: string[] = [];
  if (!isValidSha(sha)) return { ok: false, reasons: [`Invalid SHA "${sha}": expected 40-character lowercase hex SHA`] };

  const dir = opts.dir ?? receiptsDir();
  const dest = receiptPath(sha, dir);
  if (!existsSync(dest)) return { ok: false, reasons: [`Missing verification receipt at ${dest}`] };

  let receipt: VerifyReceipt;
  try {
    const parsed = JSON.parse(readFileSync(dest, 'utf8'));
    receipt = validateReceipt(parsed);
  } catch (err) {
    return { ok: false, reasons: [`Malformed verification receipt: ${(err as Error).message}`] };
  }

  if (receipt.sha !== sha) reasons.push(`Receipt SHA mismatch: expected ${sha}, found ${receipt.sha}`);
  if (receipt.verdict !== 'PASS') reasons.push(`Verdict is ${receipt.verdict} (must be PASS)`);
  if (receipt.blocked.length > 0) reasons.push(`Receipt has ${receipt.blocked.length} blocked item(s)`);
  if (receipt.failed.length > 0) reasons.push(`Receipt has ${receipt.failed.length} failed item(s)`);
  for (const p of receipt.providers) {
    if (p.state === 'FAIL' || p.state === 'BLOCKED') {
      reasons.push(`Provider ${p.provider} on ${p.machine} is ${p.state}`);
    }
  }

  if (opts.ui && receipt.kind !== 'ui') {
    reasons.push(`UI verification required (--ui), but receipt kind is "${receipt.kind}"`);
  }
  if (opts.ui || receipt.kind === 'ui') {
    if (receipt.screenshots.length === 0) reasons.push('UI receipt requires at least one screenshot');
    if (!receipt.video && !nonEmpty(receipt.videoNotApplicableReason)) {
      reasons.push('UI receipt requires video (<=120s) or videoNotApplicableReason');
    }
    if (!receipt.inspectedByOrchestrator || !receipt.inspectedAt) {
      reasons.push('UI receipt not acknowledged by Orchestrator (run verify-receipt.ts ack <sha> --files ...)');
    } else if (!receipt.inspectedFiles || receipt.inspectedFiles.length === 0) {
      reasons.push('UI receipt requires at least one Orchestrator-inspected file in inspectedFiles');
    }
  }

  return { ok: reasons.length === 0, reasons, receipt };
}

function need(flag: string, next: string | undefined): string {
  if (!next || next.startsWith('--')) throw new Error(`Missing value for ${flag}`);
  return next;
}

function parseFilesFlag(value: string): string[] {
  const parts = value.split(',').map(s => s.trim()).filter(Boolean);
  if (parts.length === 0) throw new Error('--files requires at least one file path');
  return parts;
}

function runCli(argv: string[]): void {
  const cmd = argv[0];
  if (!cmd || cmd === '--help' || cmd === '-h') { console.log(USAGE); return; }

  if (cmd === 'write') {
    let fromJsonPath: string | undefined;
    const overrides: Record<string, unknown> = {};
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--sha') overrides.sha = need(a, argv[++i]);
      else if (a === '--kind') overrides.kind = need(a, argv[++i]);
      else if (a === '--verdict') overrides.verdict = need(a, argv[++i]);
      else if (a === '--by') overrides.verifiedBy = need(a, argv[++i]);
      else if (a === '--pr') {
        const raw = need(a, argv[++i]);
        const n = Number(raw);
        if (!/^\d+$/.test(raw) || !Number.isSafeInteger(n) || n <= 0) throw new Error(`Invalid --pr: ${raw}`);
        overrides.pr = n;
      } else if (a === '--task') overrides.task = need(a, argv[++i]);
      else if (a === '--remote') overrides.remoteTarget = need(a, argv[++i]);
      else if (a === '--video-na') overrides.videoNotApplicableReason = need(a, argv[++i]);
      else if (a === '--from-json') fromJsonPath = need(a, argv[++i]);
      else throw new Error(`Unknown argument for write: ${a}`);
    }
    const base = fromJsonPath ? (JSON.parse(readFileSync(fromJsonPath, 'utf8')) as Record<string, unknown>) : {};
    const merged = { ...base, ...overrides } as WriteReceiptInput;
    const { path } = writeReceipt(merged);
    console.log(path);
    return;
  }

  if (cmd === 'ack') {
    let sha = '';
    let files: string[] | undefined;
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--files') {
        const parsed = parseFilesFlag(need(a, argv[++i]));
        files = files ? [...files, ...parsed] : parsed;
      } else if (a === '--sha') sha = need(a, argv[++i]);
      else if (!a.startsWith('-') && !sha) sha = a;
      else throw new Error(`Unknown argument for ack: ${a}`);
    }
    if (!sha) throw new Error('ack requires <sha>\n' + USAGE);
    const { path, receipt } = ackReceipt(sha, files);
    console.log(`acknowledged ${receipt.sha} (${receipt.inspectedFiles?.length ?? 0} file(s)) -> ${path}`);
    return;
  }

  if (cmd === 'show') {
    const sha = argv[1];
    if (!sha) throw new Error('show requires <sha>\n' + USAGE);
    console.log(JSON.stringify(readReceipt(sha), null, 2));
    return;
  }

  if (cmd === 'check') {
    let sha = '', ui = false;
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--ui') ui = true;
      else if (a === '--sha') sha = need(a, argv[++i]);
      else if (!a.startsWith('-') && !sha) sha = a;
      else throw new Error(`Unknown argument for check: ${a}`);
    }
    if (!sha) throw new Error('check requires <sha>\n' + USAGE);
    const res = checkReceipt(sha, { ui });
    if (res.ok) {
      console.log(`OK: receipt ${sha} (${res.receipt!.kind}, ${res.receipt!.verdict}) is ready`);
    } else {
      for (const reason of res.reasons) console.error(`FAIL: ${reason}`);
      process.exitCode = 1;
    }
    return;
  }

  throw new Error(`Unknown command: ${cmd}\n${USAGE}`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try { runCli(process.argv.slice(2)); }
  catch (err) { console.error(`verify-receipt error: ${(err as Error).message}`); process.exitCode = 1; }
}

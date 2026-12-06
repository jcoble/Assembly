#!/usr/bin/env node
// Interactive verification video recorder for real-window Pro verifiers.
// Starts a detached ffmpeg capture on $DISPLAY (or macOS avfoundation), stamps action steps into steps.jsonl,
// stops cleanly on SIGINT to finalize the MP4, and optionally runs video-slice.ts for a chaptered highlight reel.
//
// Shared contract with scripts/bench.sh down:
//   writes { pid, t0Ms, rawPath, stepsPath, display } to $DATA/bench/clip-state.json (overrideable via --state).
//
// Usage:
//   node scripts/drive/verify-clip.ts start <out-dir> [--fps 15] [--state <path>]
//   node scripts/drive/verify-clip.ts mark "<step label>" [--ok|--fail] [--state <path>]
//   node scripts/drive/verify-clip.ts stop [--slice] [--out <highlights.mp4>] [--split <dir>] [--state <path>]
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { closeSync, existsSync, mkdirSync, openSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  buildLinuxCaptureArgs,
  buildMacCaptureArgs,
  isPidAlive,
  resolveMacScreenIndex,
  stopPidCleanly,
} from './record.ts';
import { parseStepsJsonl, probeVideo, sliceVideo, type StepEntry } from './video-slice.ts';

export type ClipState = {
  pid: number;
  t0Ms: number;
  rawPath: string;
  stepsPath: string;
  display: string;
};

const USAGE = [
  'Usage:',
  '  node scripts/drive/verify-clip.ts start <out-dir> [--fps 15] [--state <path>] [--display <disp>]',
  '  node scripts/drive/verify-clip.ts mark "<step label>" [--ok|--fail] [--state <path>]',
  '  node scripts/drive/verify-clip.ts stop [--slice] [--out <highlights.mp4>] [--split <dir>] [--chapters-md <path>] [--noise 0.004] [--min-freeze 1.5] [--max-seconds 120] [--state <path>]',
].join('\n');

const repoRoot = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '');

function atomicWrite(filePath: string, content: string): void {
  mkdirSync(dirname(filePath), { recursive: true });
  const tmp = `${filePath}.tmp.${process.pid}.${randomBytes(4).toString('hex')}`;
  writeFileSync(tmp, content, 'utf8');
  renameSync(tmp, filePath);
}

export function resolveDefaultStatePath(env: NodeJS.ProcessEnv = process.env, rootDir = repoRoot): string {
  if (env.DATA) return join(env.DATA, 'bench', 'clip-state.json');
  if (env.BENCH_STATE) return join(dirname(env.BENCH_STATE), 'clip-state.json');
  const laneFile = join(rootDir, '.lane');
  let laneName = '';
  if (existsSync(laneFile)) {
    const match = readFileSync(laneFile, 'utf8').match(/^LANE_NAME=['"]?([a-z0-9][a-z0-9-]*)['"]?/m);
    if (match) laneName = match[1]!;
  }
  const dataDir = laneName && rootDir.startsWith('/Volumes/Files/assembly-worktrees/')
    ? `/Volumes/Files/assembly-worktrees/.lane-data/${laneName}`
    : join(homedir(), `assembly-dotnet${laneName ? `-${laneName}` : ''}`);
  return join(dataDir, 'bench', 'clip-state.json');
}

function readState(statePath: string): ClipState {
  if (!existsSync(statePath)) throw new Error(`No active clip recording state at ${statePath}`);
  const parsed = JSON.parse(readFileSync(statePath, 'utf8')) as Partial<ClipState>;
  if (
    typeof parsed.pid !== 'number' || typeof parsed.t0Ms !== 'number' ||
    typeof parsed.rawPath !== 'string' || typeof parsed.stepsPath !== 'string' || typeof parsed.display !== 'string'
  ) {
    throw new Error(`Malformed clip state file at ${statePath}`);
  }
  return parsed as ClipState;
}

function resolveDisplay(explicit: string | undefined, statePath: string): string {
  if (explicit) return explicit;
  if (process.env.DISPLAY) return process.env.DISPLAY;
  const benchStatePath = process.env.BENCH_STATE ?? join(dirname(statePath), 'state.json');
  if (existsSync(benchStatePath)) {
    try {
      const bench = JSON.parse(readFileSync(benchStatePath, 'utf8')) as { display?: string };
      if (typeof bench.display === 'string' && bench.display) return bench.display;
    } catch {}
  }
  throw new Error('DISPLAY is not set and no bench state.json display was found; source "$DATA/bench/env" or pass --display');
}

function writeStepsJsonl(stepsPath: string, steps: StepEntry[]): void {
  const body = steps.map(s => JSON.stringify(s)).join('\n') + (steps.length ? '\n' : '');
  atomicWrite(stepsPath, body);
}

function closeOpenStep(stepsPath: string, endRelMs: number): StepEntry[] {
  const steps = existsSync(stepsPath) ? parseStepsJsonl(readFileSync(stepsPath, 'utf8')) : [];
  const last = steps[steps.length - 1];
  if (last && last.endMs === null) {
    last.endMs = Math.max(last.startMs, Math.round(endRelMs));
    writeStepsJsonl(stepsPath, steps);
  }
  return steps;
}

export async function startClip(opts: {
  outDir: string; fps?: number; statePath?: string; display?: string;
}): Promise<ClipState> {
  const statePath = resolve(opts.statePath ?? resolveDefaultStatePath());
  if (existsSync(statePath)) {
    let existing: ClipState | undefined;
    try { existing = readState(statePath); } catch {}
    if (existing && isPidAlive(existing.pid)) {
      throw new Error(`Clip recording already running (pid ${existing.pid}, state ${statePath}); run stop first`);
    }
    rmSync(statePath, { force: true });
  }

  const outDir = resolve(opts.outDir);
  mkdirSync(outDir, { recursive: true });
  const rawPath = join(outDir, 'raw.mp4');
  const stepsPath = join(outDir, 'steps.jsonl');
  const stderrLog = join(outDir, 'ffmpeg-record.log');
  const fps = opts.fps ?? 15;

  let display: string;
  let ffmpegArgs: string[];
  if (process.platform === 'darwin') {
    const screenIdx = resolveMacScreenIndex();
    display = `avfoundation:${screenIdx}`;
    ffmpegArgs = buildMacCaptureArgs(rawPath, screenIdx, { fps });
  } else {
    display = resolveDisplay(opts.display, statePath);
    ffmpegArgs = buildLinuxCaptureArgs(rawPath, display, { fps });
  }

  const t0Ms = Date.now();
  const stderrFd = openSync(stderrLog, 'w');
  let child: ReturnType<typeof spawn>;
  try {
    child = spawn('ffmpeg', ffmpegArgs, { detached: true, stdio: ['ignore', 'ignore', stderrFd] });
  } finally {
    closeSync(stderrFd);
  }

  const early = await new Promise<{ exited: boolean; error?: Error }>(resolveEarly => {
    const timer = setTimeout(() => resolveEarly({ exited: false }), 500);
    child.once('exit', () => { clearTimeout(timer); resolveEarly({ exited: true }); });
    child.once('error', error => { clearTimeout(timer); resolveEarly({ exited: true, error }); });
  });
  child.removeAllListeners();

  if (early.exited || !child.pid) {
    const detail = early.error?.message || (existsSync(stderrLog) ? readFileSync(stderrLog, 'utf8').trim() : '') || 'ffmpeg exited immediately';
    throw new Error(`verify-clip failed to start ffmpeg: ${detail}`);
  }
  child.unref();

  atomicWrite(stepsPath, '');
  const state: ClipState = { pid: child.pid, t0Ms, rawPath, stepsPath, display };
  atomicWrite(statePath, JSON.stringify(state, null, 2) + '\n');
  return state;
}

export function markClip(opts: { label: string; ok?: boolean; statePath?: string; nowMs?: number }): StepEntry {
  const statePath = resolve(opts.statePath ?? resolveDefaultStatePath());
  const state = readState(statePath);
  const label = opts.label.trim();
  if (!label) throw new Error('Step label must not be empty');
  const relMs = Math.max(0, Math.round((opts.nowMs ?? Date.now()) - state.t0Ms));
  const steps = closeOpenStep(state.stepsPath, relMs);
  const entry: StepEntry = { index: steps.length + 1, label, ok: opts.ok ?? true, startMs: relMs, endMs: null };
  steps.push(entry);
  writeStepsJsonl(state.stepsPath, steps);
  return entry;
}

export async function stopClip(opts: {
  statePath?: string; slice?: boolean; outPath?: string; splitDir?: string;
  chaptersMdPath?: string; noise?: number; minFreezeSec?: number; maxSeconds?: number;
}): Promise<{ state: ClipState; stopResult: string; sliced?: Awaited<ReturnType<typeof sliceVideo>>; rawDurationSec?: number }> {
  const statePath = resolve(opts.statePath ?? resolveDefaultStatePath());
  const state = readState(statePath);
  const endRelMs = Math.max(0, Date.now() - state.t0Ms);
  closeOpenStep(state.stepsPath, endRelMs);

  const stopResult = await stopPidCleanly(state.pid, 10_000);
  rmSync(statePath, { force: true });

  if (opts.slice) {
    const outPath = resolve(opts.outPath ?? join(dirname(state.rawPath), 'highlights.mp4'));
    const sliced = await sliceVideo({
      rawPath: state.rawPath,
      outPath,
      stepsPath: state.stepsPath,
      chaptersMdPath: opts.chaptersMdPath,
      splitDir: opts.splitDir,
      noise: opts.noise,
      minFreezeSec: opts.minFreezeSec,
      maxSeconds: opts.maxSeconds,
    });
    return { state, stopResult, sliced };
  }

  let rawDurationSec: number | undefined;
  if (existsSync(state.rawPath)) {
    try { rawDurationSec = Number((probeVideo(state.rawPath).durationMs / 1000).toFixed(2)); } catch {}
  }
  return { state, stopResult, rawDurationSec };
}

function need(flag: string, next: string | undefined): string {
  if (!next || next.startsWith('--')) throw new Error(`Missing value for ${flag}`);
  return next;
}

function needPos(flag: string, next: string | undefined): number {
  const val = Number(need(flag, next));
  if (!Number.isFinite(val) || val <= 0) throw new Error(`${flag} must be a positive number`);
  return val;
}

async function main(): Promise<void> {
  const argv = process.argv.slice(2);
  const cmd = argv[0];
  if (!cmd || cmd === '--help' || cmd === '-h') { console.log(USAGE); return; }

  if (cmd === 'start') {
    let outDir = '', fps: number | undefined, statePath: string | undefined, display: string | undefined;
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--fps') fps = needPos(a, argv[++i]);
      else if (a === '--state') statePath = need(a, argv[++i]);
      else if (a === '--display') display = need(a, argv[++i]);
      else if (!a.startsWith('-') && !outDir) outDir = a;
      else throw new Error(`Unknown argument for start: ${a}`);
    }
    if (!outDir) throw new Error('start requires <out-dir>\n' + USAGE);
    const state = await startClip({ outDir, fps, statePath, display });
    console.log(`recording started: pid=${state.pid} display=${state.display} raw=${state.rawPath}`);
    return;
  }

  if (cmd === 'mark') {
    let label = '', ok = true, statePath: string | undefined;
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--ok') ok = true;
      else if (a === '--fail') ok = false;
      else if (a === '--state') statePath = need(a, argv[++i]);
      else if (!a.startsWith('-') && !label) label = a;
      else throw new Error(`Unknown argument for mark: ${a}`);
    }
    if (!label) throw new Error('mark requires "<step label>"\n' + USAGE);
    const entry = markClip({ label, ok, statePath });
    console.log(`marked step ${entry.index}: ${entry.label} at ${(entry.startMs / 1000).toFixed(1)}s (${entry.ok ? 'ok' : 'FAIL'})`);
    return;
  }

  if (cmd === 'stop') {
    let slice = false, outPath: string | undefined, splitDir: string | undefined, chaptersMdPath: string | undefined;
    let statePath: string | undefined, noise: number | undefined, minFreezeSec: number | undefined, maxSeconds: number | undefined;
    for (let i = 1; i < argv.length; i++) {
      const a = argv[i]!;
      if (a === '--slice') slice = true;
      else if (a === '--out') outPath = need(a, argv[++i]);
      else if (a === '--split') splitDir = need(a, argv[++i]);
      else if (a === '--chapters-md') chaptersMdPath = need(a, argv[++i]);
      else if (a === '--state') statePath = need(a, argv[++i]);
      else if (a === '--noise') noise = needPos(a, argv[++i]);
      else if (a === '--min-freeze') minFreezeSec = needPos(a, argv[++i]);
      else if (a === '--max-seconds') maxSeconds = needPos(a, argv[++i]);
      else throw new Error(`Unknown argument for stop: ${a}`);
    }
    const res = await stopClip({ statePath, slice, outPath, splitDir, chaptersMdPath, noise, minFreezeSec, maxSeconds });
    if (res.sliced) {
      console.log(`clip stopped (${res.stopResult}) and sliced (${res.sliced.mode}): ${res.sliced.outPath} (${res.sliced.durationSec}s)`);
      console.log(`chapters index: ${res.sliced.chaptersMdPath}`);
      if (res.sliced.splitFiles.length) console.log(`split clips: ${res.sliced.splitFiles.length}`);
      if (res.sliced.chaptersMarkdown.trim()) console.log('\n' + res.sliced.chaptersMarkdown.trim());
    } else {
      console.log(`clip stopped (${res.stopResult}): raw=${res.state.rawPath}${res.rawDurationSec !== undefined ? ` (${res.rawDurationSec}s)` : ''} steps=${res.state.stepsPath}`);
    }
    return;
  }

  throw new Error(`Unknown command: ${cmd}\n${USAGE}`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch(err => { console.error(`verify-clip error: ${(err as Error).message}`); process.exitCode = 1; });
}

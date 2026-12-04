// High-res verification screen capture for Linux (x11grab) and macOS (avfoundation), plus window screenshots.
//
// IMPORTANT: Never record video while measuring idle CPU (< 1%) or latency/RSS benchmarks — Lavapipe + libx264
// adds measurable CPU overhead that skews performance measurements.
//
// The ffmpeg process is ours: started here, stopped cleanly by SIGINT so MP4 moov atoms finalize, and verified gone.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { mkdirSync } from 'node:fs';
import { dirname } from 'node:path';

export type Video = {
  pid: number;
  startedAtMs: number;
  stop(): Promise<void>;
};

export type StartVideoOpts = {
  fps?: number;
  videoSize?: string;
  preset?: string;
  crf?: number;
  tune?: string;
};

export type MacCrop = { x: number; y: number; w: number; h: number };

export type StartMacVideoOpts = {
  fps?: number;
  screenIndex?: string;
  crop?: MacCrop;
  scaleFactor?: number;
  bitrate?: string;
};

const MAC_TCC_HINT =
  'macOS Screen Recording (TCC) permission is required. Enable Screen Recording for your terminal/runner in ' +
  'System Settings -> Privacy & Security -> Screen & System Audio Recording, restart the terminal, and retry.';

function validPositive(value: number, name: string): number {
  if (!Number.isFinite(value) || value <= 0) throw new Error(`${name} must be a positive number (got ${value})`);
  return value;
}

export function buildLinuxCaptureArgs(file: string, display: string, opts: StartVideoOpts = {}): string[] {
  const fps = validPositive(opts.fps ?? 15, 'fps');
  const videoSize = opts.videoSize ?? '1710x990';
  const preset = opts.preset ?? 'veryfast';
  const crf = opts.crf ?? 20;
  const tune = opts.tune ?? 'stillimage';
  return [
    '-y', '-loglevel', 'error',
    '-f', 'x11grab', '-framerate', String(fps), '-video_size', videoSize, '-i', display,
    '-c:v', 'libx264', '-preset', preset, '-crf', String(crf), '-tune', tune,
    '-pix_fmt', 'yuv420p', '-movflags', '+faststart',
    file,
  ];
}

export function parseAvfoundationScreenIndex(stderr: string): string {
  let inVideo = false;
  let fallback: string | undefined;
  for (const rawLine of stderr.split(/\r?\n/)) {
    if (/AVFoundation video devices:/i.test(rawLine)) { inVideo = true; continue; }
    if (/AVFoundation audio devices:/i.test(rawLine)) { inVideo = false; continue; }
    if (!inVideo) continue;
    const match = rawLine.match(/\[(\d+)\]\s+Capture screen (\d+)\b/i);
    if (!match) continue;
    if (match[2] === '0') return match[1]!;
    fallback ??= match[1];
  }
  if (fallback !== undefined) return fallback;
  throw new Error(`No avfoundation "Capture screen 0" device found. ${MAC_TCC_HINT}`);
}

export function resolveMacScreenIndex(): string {
  const res = spawnSync('ffmpeg', ['-hide_banner', '-f', 'avfoundation', '-list_devices', 'true', '-i', ''], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  if (res.error) throw new Error(`Failed to run ffmpeg for avfoundation device lookup: ${res.error.message}`);
  return parseAvfoundationScreenIndex(`${res.stdout ?? ''}\n${res.stderr ?? ''}`);
}

export function buildMacCaptureArgs(file: string, screenIndex: string, opts: StartMacVideoOpts = {}): string[] {
  const fps = validPositive(opts.fps ?? 15, 'fps');
  const bitrate = opts.bitrate ?? '6M';
  const args = [
    '-y', '-loglevel', 'error',
    '-f', 'avfoundation', '-framerate', String(fps), '-capture_cursor', '1', '-i', `${screenIndex}:none`,
  ];
  if (opts.crop) {
    const scale = validPositive(opts.scaleFactor ?? 2, 'scaleFactor');
    const x = Math.max(0, Math.round(opts.crop.x * scale));
    const y = Math.max(0, Math.round(opts.crop.y * scale));
    // yuv420p / h264_videotoolbox require even width and height.
    const w = Math.max(2, Math.round(opts.crop.w * scale) & ~1);
    const h = Math.max(2, Math.round(opts.crop.h * scale) & ~1);
    args.push('-vf', `crop=${w}:${h}:${x}:${y}`);
  }
  args.push('-c:v', 'h264_videotoolbox', '-b:v', bitrate, '-pix_fmt', 'yuv420p', '-movflags', '+faststart', file);
  return args;
}

function waitWithTimeout<T>(promise: Promise<T>, ms: number, fallback: T): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => resolve(fallback), ms);
    promise.then(
      value => { clearTimeout(timer); resolve(value); },
      error => { clearTimeout(timer); reject(error); },
    );
  });
}

async function spawnRecorder(args: string[], file: string, macHint: boolean): Promise<Video> {
  mkdirSync(dirname(file), { recursive: true });
  const startedAtMs = Date.now();
  const ffmpeg = spawn('ffmpeg', args, { stdio: ['ignore', 'ignore', 'pipe'] });
  let said = '';
  ffmpeg.stderr!.on('data', data => { said += String(data); });
  const exited = once(ffmpeg, 'exit').then(() => true);
  const errored = once(ffmpeg, 'error').then(([err]) => { throw err; });
  // Prevent unhandled rejection if only one of exit/error fires.
  exited.catch(() => {});
  errored.catch(() => {});
  // ffmpeg that can't open the display ends at once; one that records keeps going.
  const early = await waitWithTimeout(Promise.race([exited, errored]), 500, false);
  if (early || !ffmpeg.pid) {
    const detail = said.trim() || 'ffmpeg exited immediately';
    const isTcc = macHint && /permission|not authorized|not permitted|cannot open|screen recording|input\/output|could not run/i.test(detail);
    throw new Error(isTcc ? `macOS video did not start: ${detail}. ${MAC_TCC_HINT}` : `video did not start: ${detail}`);
  }
  const pid = ffmpeg.pid;
  return {
    pid,
    startedAtMs,
    async stop() {
      if (ffmpeg.exitCode !== null || ffmpeg.signalCode !== null) return;
      ffmpeg.kill('SIGINT'); // ffmpeg finishes the file cleanly on SIGINT.
      const ended = await waitWithTimeout(exited, 10_000, false);
      if (!ended) {
        ffmpeg.kill('SIGKILL');
        await exited;
      }
    },
  };
}

export async function startVideo(file: string, display: string, opts: StartVideoOpts = {}): Promise<Video> {
  const args = buildLinuxCaptureArgs(file, display, opts);
  return spawnRecorder(args, file, false);
}

export async function startMacVideo(file: string, opts: StartMacVideoOpts = {}): Promise<Video> {
  if (process.platform !== 'darwin' && !opts.screenIndex) {
    throw new Error(`startMacVideo requires macOS (darwin), current platform is ${process.platform}`);
  }
  const screenIndex = opts.screenIndex ?? resolveMacScreenIndex();
  const args = buildMacCaptureArgs(file, screenIndex, opts);
  return spawnRecorder(args, file, true);
}

export function isPidAlive(pid: number): boolean {
  if (!Number.isSafeInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return (err as NodeJS.ErrnoException).code === 'EPERM';
  }
}

export async function stopPidCleanly(pid: number, timeoutMs = 10_000): Promise<'stopped' | 'killed' | 'already-gone'> {
  if (!isPidAlive(pid)) return 'already-gone';
  try { process.kill(pid, 'SIGINT'); } catch { return 'already-gone'; }
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (!isPidAlive(pid)) return 'stopped';
    await new Promise<void>(resolve => setTimeout(resolve, 100));
  }
  if (!isPidAlive(pid)) return 'stopped';
  try { process.kill(pid, 'SIGKILL'); } catch { return 'stopped'; }
  const killDeadline = Date.now() + 2_000;
  while (Date.now() < killDeadline && isPidAlive(pid)) {
    await new Promise<void>(resolve => setTimeout(resolve, 100));
  }
  return 'killed';
}

export function shot(file: string): void {
  execFileSync(`${process.env.HOME}/.local/bin/assembly-native-ui`, ['shot', file], { stdio: 'ignore' });
}

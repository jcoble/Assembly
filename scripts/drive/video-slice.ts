#!/usr/bin/env node
// Auto-slices high-res verification recordings into a <=120s chaptered highlight reel with burned caption pills.
// Mode A (primary): action-driven slicing from steps.jsonl (+1.0s pre-roll, +1.5s post-roll, 8x compression on >3.5s
//   wait spans keeping [start..start+1.5s] and [end-1.5s..end+1.0s] at 1x).
// Mode B (fallback): 2-pass freezedetect with tunable --noise (default 0.004) & --min-freeze (default 1.5s), merging
//   sub-1s jitter blips, preserving 0.6s entry + 0.4s exit readable bookends, and compressing idle middles at 8x.
// Usage: node scripts/drive/video-slice.ts <raw.mp4> --out <highlights.mp4> [--steps <steps.jsonl>]
//   [--chapters-md <chapters.md>] [--split <dir>] [--noise 0.004] [--min-freeze 1.5] [--max-seconds 120]
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export type StepEntry = { index: number; label: string; ok: boolean; startMs: number; endMs: number | null };
export type FreezeSpan = { startMs: number; endMs: number };
export type PlanSegment = {
  rawStartMs: number; rawEndMs: number; speed: number;
  chapterIndex: number; caption: string; ok: boolean; badge?: string;
};
export type ChapterEntry = { index: number; title: string; startMs: number; endMs: number; ok: boolean };
export type SlicePlan = {
  mode: 'steps' | 'freezedetect'; segments: PlanSegment[]; chapters: ChapterEntry[]; estimatedDurationMs: number;
};
export type SliceOptions = {
  rawPath: string; outPath: string; stepsPath?: string; chaptersMdPath?: string; splitDir?: string;
  noise?: number; minFreezeSec?: number; maxSeconds?: number; fps?: number;
};
export type SliceResult = {
  outPath: string; chaptersMdPath: string; durationSec: number; mode: 'steps' | 'freezedetect';
  chapters: ChapterEntry[]; chaptersMarkdown: string; splitFiles: string[];
};
export type ProbeInfo = {
  durationMs: number; fps: number; chapters: Array<{ startMs: number; endMs: number; title: string }>;
};

const PRE_ROLL_MS = 1000, POST_ROLL_SHORT_MS = 1500, POST_ROLL_LONG_MS = 1000;
const LONG_WAIT_THRESHOLD_MS = 3500, LONG_WAIT_BOOKEND_MS = 1500;
const FREEZE_ENTRY_MS = 600, FREEZE_EXIT_MS = 400, FREEZE_JITTER_MERGE_MS = 1000;
const MIN_RAW_SEGMENT_MS = 80, MIN_FAST_MIDDLE_MS = 400, DEFAULT_FAST_SPEED = 8;

const MAC_FONT_CANDIDATES = [
  '/System/Library/Fonts/SFNS.ttf',
  '/System/Library/Fonts/Supplemental/Arial Bold.ttf',
  '/System/Library/Fonts/HelveticaNeue.ttc',
  '/System/Library/Fonts/Helvetica.ttc',
  '/Library/Fonts/Arial Bold.ttf',
];

const clamp = (value: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, value));

export function parseStepsJsonl(content: string): StepEntry[] {
  const entries: StepEntry[] = [];
  for (const raw of content.split(/\r?\n/)) {
    const line = raw.trim();
    if (!line) continue;
    const parsed = JSON.parse(line) as Record<string, unknown>;
    const startMs = Number(parsed.startMs);
    if (!Number.isFinite(startMs)) continue;
    const endRaw = parsed.endMs === null || parsed.endMs === undefined ? null : Number(parsed.endMs);
    const label = String(parsed.label ?? parsed.what ?? `Step ${entries.length + 1}`).trim();
    const index = Number.isSafeInteger(parsed.index) && Number(parsed.index) > 0 ? Number(parsed.index) : entries.length + 1;
    const ok = parsed.ok === undefined ? true : Boolean(parsed.ok);
    entries.push({
      index, label, ok,
      startMs: Math.max(0, Math.round(startMs)),
      endMs: endRaw === null || !Number.isFinite(endRaw) ? null : Math.max(0, Math.round(endRaw)),
    });
  }
  return entries;
}

function stepTitle(index: number, label: string, ok: boolean): string {
  const numbered = /^\d+\.\s/.test(label) ? label : `${index}. ${label}`;
  return ok ? numbered : `${numbered} (FAIL)`;
}

function computeTimeline(segments: PlanSegment[], mode: 'steps' | 'freezedetect'): SlicePlan {
  const filtered = segments.filter(s => s.rawEndMs - s.rawStartMs >= MIN_RAW_SEGMENT_MS);
  const chapters: ChapterEntry[] = [];
  let outCursor = 0;
  for (const seg of filtered) {
    const outDur = Math.max(1, Math.round((seg.rawEndMs - seg.rawStartMs) / seg.speed));
    const segStart = outCursor;
    outCursor += outDur;
    const last = chapters[chapters.length - 1];
    if (last && last.index === seg.chapterIndex) last.endMs = outCursor;
    else chapters.push({ index: seg.chapterIndex, title: seg.caption, startMs: segStart, endMs: outCursor, ok: seg.ok });
  }
  return { mode, segments: filtered, chapters, estimatedDurationMs: outCursor };
}

const badgeWithSpeed = (badge: string | undefined, speed: number): string | undefined =>
  badge ? badge.replace(/^\d+(?:\.\d+)?x\b/, `${speed}x`) : undefined;

export function enforceMaxDuration(plan: SlicePlan, maxSeconds = 120): SlicePlan {
  const limitMs = Math.max(1000, Math.round(maxSeconds * 1000));
  if (plan.estimatedDurationMs <= limitMs || plan.segments.length === 0) return plan;

  const targetMs = Math.max(1000, limitMs - 250);
  const segs = plan.segments.map(s => ({ ...s }));

  // Phase 1: tighten wait compression first so 1x bookends stay real-time whenever possible.
  const slowMs = segs.filter(s => s.speed <= 1).reduce((acc, s) => acc + (s.rawEndMs - s.rawStartMs), 0);
  const fastRawMs = segs.filter(s => s.speed > 1).reduce((acc, s) => acc + (s.rawEndMs - s.rawStartMs), 0);
  if (fastRawMs > 0) {
    const fastBudget = Math.max(250, targetMs - slowMs);
    const desiredSpeed = slowMs < targetMs ? Math.min(64, Math.max(DEFAULT_FAST_SPEED, Math.ceil(fastRawMs / fastBudget))) : 32;
    for (const seg of segs) {
      if (seg.speed > 1) {
        seg.speed = Math.max(seg.speed, desiredSpeed);
        seg.badge = badgeWithSpeed(seg.badge, seg.speed);
      }
    }
    const updated = computeTimeline(segs, plan.mode);
    if (updated.estimatedDurationMs <= limitMs) return updated;
  }

  // Phase 2: if 1x footage alone still exceeds the cap, uniformly scale segment speeds.
  const current = computeTimeline(segs, plan.mode);
  if (current.estimatedDurationMs > limitMs) {
    const factor = current.estimatedDurationMs / targetMs;
    for (const seg of segs) {
      seg.speed = Number((seg.speed * factor).toFixed(3));
      if (seg.badge) seg.badge = badgeWithSpeed(seg.badge, Math.round(seg.speed));
    }
  }
  return computeTimeline(segs, plan.mode);
}

export function planActionSlices(steps: StepEntry[], durationMs: number, opts: { maxSeconds?: number } = {}): SlicePlan {
  const totalMs = Math.max(0, Math.round(durationMs));
  const sorted = [...steps].sort((a, b) => a.startMs - b.startMs || a.index - b.index);
  const segments: PlanSegment[] = [];
  let cursor = 0;

  for (let i = 0; i < sorted.length; i++) {
    const step = sorted[i]!;
    const s = clamp(step.startMs, 0, totalMs);
    const e = clamp(step.endMs ?? totalMs, s, totalMs);
    const isLong = e - s > LONG_WAIT_THRESHOLD_MS;
    const chapterIndex = i + 1;
    const caption = stepTitle(step.index, step.label, step.ok);

    const idealStart = Math.max(0, s - PRE_ROLL_MS);
    let idealEnd = Math.min(totalMs, e + (isLong ? POST_ROLL_LONG_MS : POST_ROLL_SHORT_MS));
    // Merge overlapping pre/post-roll cleanly at the next step's start without duplicating footage.
    if (i + 1 < sorted.length) {
      const nextStart = clamp(sorted[i + 1]!.startMs, 0, totalMs);
      if (nextStart >= e && idealEnd > nextStart) idealEnd = nextStart;
      else if (nextStart < e) idealEnd = Math.max(e, Math.min(idealEnd, nextStart));
    }

    const winStart = Math.max(cursor, idealStart);
    const winEnd = Math.max(winStart, idealEnd);
    if (winEnd - winStart < MIN_RAW_SEGMENT_MS) continue;

    if (isLong) {
      const entryEnd = clamp(s + LONG_WAIT_BOOKEND_MS, winStart, winEnd);
      const exitStart = clamp(e - LONG_WAIT_BOOKEND_MS, entryEnd, winEnd);
      if (exitStart - entryEnd >= MIN_FAST_MIDDLE_MS) {
        if (entryEnd - winStart >= MIN_RAW_SEGMENT_MS) {
          segments.push({ rawStartMs: winStart, rawEndMs: entryEnd, speed: 1, chapterIndex, caption, ok: step.ok });
        }
        segments.push({
          rawStartMs: entryEnd, rawEndMs: exitStart, speed: DEFAULT_FAST_SPEED,
          chapterIndex, caption, ok: step.ok, badge: `${DEFAULT_FAST_SPEED}x waiting...`,
        });
        if (winEnd - exitStart >= MIN_RAW_SEGMENT_MS) {
          segments.push({ rawStartMs: exitStart, rawEndMs: winEnd, speed: 1, chapterIndex, caption, ok: step.ok });
        }
      } else {
        segments.push({ rawStartMs: winStart, rawEndMs: winEnd, speed: 1, chapterIndex, caption, ok: step.ok });
      }
    } else {
      segments.push({ rawStartMs: winStart, rawEndMs: winEnd, speed: 1, chapterIndex, caption, ok: step.ok });
    }
    cursor = winEnd;
  }

  if (segments.length === 0 && totalMs >= MIN_RAW_SEGMENT_MS) {
    segments.push({ rawStartMs: 0, rawEndMs: totalMs, speed: 1, chapterIndex: 1, caption: '1. Recording', ok: true });
  }
  return enforceMaxDuration(computeTimeline(segments, 'steps'), opts.maxSeconds ?? 120);
}

export function parseFreezeDetect(stderr: string, durationMs: number): FreezeSpan[] {
  const totalMs = Math.max(0, Math.round(durationMs));
  const freezes: FreezeSpan[] = [];
  let pendingStart: number | undefined;
  for (const line of stderr.split(/\r?\n/)) {
    const startMatch = line.match(/lavfi\.freezedetect\.freeze_start:\s*([0-9]+(?:\.[0-9]+)?)/);
    if (startMatch) { pendingStart = clamp(Math.round(Number(startMatch[1]) * 1000), 0, totalMs); continue; }
    const endMatch = line.match(/lavfi\.freezedetect\.freeze_end:\s*([0-9]+(?:\.[0-9]+)?)/);
    if (endMatch && pendingStart !== undefined) {
      const endMs = clamp(Math.round(Number(endMatch[1]) * 1000), pendingStart, totalMs);
      if (endMs > pendingStart) freezes.push({ startMs: pendingStart, endMs });
      pendingStart = undefined;
    }
  }
  if (pendingStart !== undefined && totalMs > pendingStart) freezes.push({ startMs: pendingStart, endMs: totalMs });
  return freezes;
}

export function mergeFreezeJitter(freezes: FreezeSpan[], jitterMs = FREEZE_JITTER_MERGE_MS): FreezeSpan[] {
  if (freezes.length <= 1) return freezes.map(f => ({ ...f }));
  const sorted = [...freezes].sort((a, b) => a.startMs - b.startMs);
  const merged: FreezeSpan[] = [{ ...sorted[0]! }];
  for (let i = 1; i < sorted.length; i++) {
    const prev = merged[merged.length - 1]!;
    const curr = sorted[i]!;
    if (curr.startMs - prev.endMs < jitterMs) prev.endMs = Math.max(prev.endMs, curr.endMs);
    else merged.push({ ...curr });
  }
  return merged;
}

export function planFreezeSlices(freezes: FreezeSpan[], durationMs: number, opts: { maxSeconds?: number } = {}): SlicePlan {
  const totalMs = Math.max(0, Math.round(durationMs));
  const merged = mergeFreezeJitter(freezes);
  const pieces: Array<{ rawStartMs: number; rawEndMs: number; speed: number }> = [];
  let cursor = 0;

  const pushPiece = (rawStartMs: number, rawEndMs: number, speed: number) => {
    if (rawEndMs - rawStartMs < MIN_RAW_SEGMENT_MS) return;
    const prev = pieces[pieces.length - 1];
    if (prev && prev.speed === speed && Math.abs(prev.rawEndMs - rawStartMs) <= 1) prev.rawEndMs = rawEndMs;
    else pieces.push({ rawStartMs, rawEndMs, speed });
  };

  for (const freeze of merged) {
    const fStart = clamp(freeze.startMs, cursor, totalMs);
    const fEnd = clamp(freeze.endMs, fStart, totalMs);
    if (fStart > cursor) pushPiece(cursor, fStart, 1);
    const entryEnd = Math.min(fEnd, fStart + FREEZE_ENTRY_MS);
    const exitStart = Math.max(entryEnd, fEnd - FREEZE_EXIT_MS);
    if (exitStart - entryEnd >= MIN_FAST_MIDDLE_MS) {
      pushPiece(fStart, entryEnd, 1);
      pushPiece(entryEnd, exitStart, DEFAULT_FAST_SPEED);
      pushPiece(exitStart, fEnd, 1);
    } else {
      pushPiece(fStart, fEnd, 1);
    }
    cursor = fEnd;
  }
  if (cursor < totalMs) pushPiece(cursor, totalMs, 1);
  if (pieces.length === 0 && totalMs >= MIN_RAW_SEGMENT_MS) pieces.push({ rawStartMs: 0, rawEndMs: totalMs, speed: 1 });

  let actionIndex = 0;
  const segments: PlanSegment[] = pieces.map(piece => {
    if (piece.speed <= 1 || actionIndex === 0) actionIndex++;
    return {
      rawStartMs: piece.rawStartMs, rawEndMs: piece.rawEndMs, speed: piece.speed,
      chapterIndex: actionIndex, caption: `Action ${actionIndex}`, ok: true,
      ...(piece.speed > 1 ? { badge: `${piece.speed}x idle` } : {}),
    };
  });
  return enforceMaxDuration(computeTimeline(segments, 'freezedetect'), opts.maxSeconds ?? 120);
}

export const escapeFfmetadataValue = (text: string): string =>
  text.replace(/\r?\n/g, ' ').replace(/\\/g, '\\\\').replace(/=/g, '\\=').replace(/;/g, '\\;').replace(/#/g, '\\#');

export function buildFfmetadata(chapters: ChapterEntry[]): string {
  const lines = [';FFMETADATA1'];
  for (const ch of chapters) {
    const start = Math.max(0, Math.round(ch.startMs));
    const end = Math.max(start + 1, Math.round(ch.endMs));
    lines.push('[CHAPTER]', 'TIMEBASE=1/1000', `START=${start}`, `END=${end}`, `title=${escapeFfmetadataValue(ch.title)}`);
  }
  return lines.join('\n') + '\n';
}

export function formatTimestamp(ms: number): string {
  const totalSec = Math.max(0, Math.floor(ms / 1000));
  return `${Math.floor(totalSec / 60)}:${String(totalSec % 60).padStart(2, '0')}`;
}

export const formatChaptersMarkdown = (chapters: ChapterEntry[]): string =>
  chapters.map(ch => `- ${formatTimestamp(ch.startMs)} — ${ch.title}`).join('\n') + (chapters.length ? '\n' : '');

export function slugifyChapter(index: number, title: string): string {
  const slug = title.replace(/^\d+\.\s*/, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 48) || 'step';
  return `${String(index).padStart(2, '0')}-${slug}.mp4`;
}

export function resolveCaptionFont(platform: NodeJS.Platform = process.platform): string | undefined {
  if (platform === 'linux') {
    const res = spawnSync('fc-match', ['-f', '%{file}', 'DejaVu Sans:bold'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    const matched = res.status === 0 ? res.stdout.trim() : '';
    if (matched && existsSync(matched)) return matched;
    const fallback = '/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf';
    if (existsSync(fallback)) return fallback;
  }
  if (platform === 'darwin') {
    for (const candidate of MAC_FONT_CANDIDATES) if (existsSync(candidate)) return candidate;
  }
  return undefined;
}

const escapeFilterOptionPath = (filePath: string): string =>
  filePath.replace(/\\/g, '\\\\').replace(/:/g, '\\:').replace(/'/g, "\\'");

export function buildFilterGraph(
  plan: SlicePlan,
  opts: { tempDir: string; fps: number; fontFile?: string },
): { filterGraph: string; textFiles: Array<{ path: string; content: string }> } {
  const textFiles: Array<{ path: string; content: string }> = [];
  const chains: string[] = [];
  const fontPart = opts.fontFile ? `fontfile=${escapeFilterOptionPath(opts.fontFile)}:` : '';
  const targetFps = Math.max(1, Math.round(opts.fps));
  const single = plan.segments.length === 1;

  for (let i = 0; i < plan.segments.length; i++) {
    const seg = plan.segments[i]!;
    const ptsExpr = seg.speed === 1 ? 'PTS-STARTPTS' : `${Number((1 / seg.speed).toFixed(6))}*(PTS-STARTPTS)`;
    const capFile = join(opts.tempDir, `cap-${i}.txt`);
    textFiles.push({ path: capFile, content: seg.caption });
    const boxColor = seg.ok ? 'black@0.72' : '0x991b1b@0.85';
    const filters = [
      `trim=start=${(seg.rawStartMs / 1000).toFixed(3)}:end=${(seg.rawEndMs / 1000).toFixed(3)}`,
      `setpts=${ptsExpr}`,
      `fps=${targetFps}`,
      `drawtext=${fontPart}textfile=${escapeFilterOptionPath(capFile)}:expansion=none:fontcolor=white:fontsize=20:box=1:boxcolor=${boxColor}:boxborderw=10:x=24:y=20`,
    ];
    if (seg.badge) {
      const badgeFile = join(opts.tempDir, `badge-${i}.txt`);
      textFiles.push({ path: badgeFile, content: seg.badge });
      filters.push(`drawtext=${fontPart}textfile=${escapeFilterOptionPath(badgeFile)}:expansion=none:fontcolor=white:fontsize=18:box=1:boxcolor=0x1e293b@0.75:boxborderw=8:x=w-tw-24:y=20`);
    }
    chains.push(`[0:v]${filters.join(',')}${single ? '[vout]' : `[v${i}]`}`);
  }
  if (!single) chains.push(`${plan.segments.map((_, i) => `[v${i}]`).join('')}concat=n=${plan.segments.length}:v=1:a=0[vout]`);
  return { filterGraph: chains.join(';\n'), textFiles };
}

export function probeVideo(file: string): ProbeInfo {
  const raw = execFileSync('ffprobe', ['-v', 'error', '-show_format', '-show_streams', '-show_chapters', '-of', 'json', file], { encoding: 'utf8' });
  const parsed = JSON.parse(raw) as {
    format?: { duration?: string };
    streams?: Array<{ codec_type?: string; avg_frame_rate?: string; r_frame_rate?: string }>;
    chapters?: Array<{ start_time?: string; end_time?: string; tags?: { title?: string } }>;
  };
  const durationSec = Number(parsed.format?.duration ?? 0);
  if (!Number.isFinite(durationSec) || durationSec <= 0) throw new Error(`ffprobe could not read duration of ${file}`);
  const vStream = parsed.streams?.find(s => s.codec_type === 'video');
  const rateStr = vStream?.avg_frame_rate && vStream.avg_frame_rate !== '0/0' ? vStream.avg_frame_rate : vStream?.r_frame_rate;
  let fps = 15;
  if (rateStr?.includes('/')) {
    const [num, den] = rateStr.split('/').map(Number);
    if (num && den && Number.isFinite(num / den) && num / den > 0 && num / den <= 120) fps = Math.round(num / den);
  }
  const chapters = (parsed.chapters ?? []).map(ch => ({
    startMs: Math.round(Number(ch.start_time ?? 0) * 1000),
    endMs: Math.round(Number(ch.end_time ?? 0) * 1000),
    title: String(ch.tags?.title ?? ''),
  }));
  return { durationMs: Math.round(durationSec * 1000), fps, chapters };
}

function detectFreezes(rawPath: string, durationMs: number, noise: number, minFreezeSec: number): FreezeSpan[] {
  const res = spawnSync(
    'ffmpeg',
    ['-hide_banner', '-i', rawPath, '-vf', `freezedetect=noise=${noise}:duration=${minFreezeSec}`, '-f', 'null', '-'],
    { encoding: 'utf8', stdio: ['ignore', 'ignore', 'pipe'], maxBuffer: 16 * 1024 * 1024 },
  );
  if (res.error) throw res.error;
  if (res.status !== 0) throw new Error(`freezedetect failed (exit ${res.status}): ${(res.stderr ?? '').trim()}`);
  return parseFreezeDetect(res.stderr ?? '', durationMs);
}

export async function sliceVideo(opts: SliceOptions): Promise<SliceResult> {
  const rawPath = resolve(opts.rawPath);
  const outPath = resolve(opts.outPath);
  const chaptersMdPath = resolve(opts.chaptersMdPath ?? join(dirname(outPath), 'chapters.md'));
  const maxSeconds = opts.maxSeconds ?? 120, noise = opts.noise ?? 0.004, minFreezeSec = opts.minFreezeSec ?? 1.5;

  const probed = probeVideo(rawPath);
  const fps = opts.fps ?? probed.fps;
  const steps = opts.stepsPath && existsSync(opts.stepsPath) ? parseStepsJsonl(readFileSync(opts.stepsPath, 'utf8')) : [];
  const plan = steps.length > 0
    ? planActionSlices(steps, probed.durationMs, { maxSeconds })
    : planFreezeSlices(detectFreezes(rawPath, probed.durationMs, noise, minFreezeSec), probed.durationMs, { maxSeconds });

  mkdirSync(dirname(outPath), { recursive: true });
  mkdirSync(dirname(chaptersMdPath), { recursive: true });
  const workDir = mkdtempSync(join(tmpdir(), 'assembly-vslice-'));
  try {
    const { filterGraph, textFiles } = buildFilterGraph(plan, { tempDir: workDir, fps, fontFile: resolveCaptionFont() });
    for (const tf of textFiles) writeFileSync(tf.path, tf.content, 'utf8');
    const fcPath = join(workDir, 'filter-graph.txt');
    const metaPath = join(workDir, 'chapters.ffmeta');
    writeFileSync(fcPath, filterGraph, 'utf8');
    writeFileSync(metaPath, buildFfmetadata(plan.chapters), 'utf8');
    execFileSync('ffmpeg', [
      '-y', '-loglevel', 'error', '-i', rawPath, '-i', metaPath,
      '-filter_complex_script', fcPath, '-map', '[vout]', '-map_chapters', '1',
      '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '20', '-tune', 'stillimage',
      '-pix_fmt', 'yuv420p', '-movflags', '+faststart', outPath,
    ], { stdio: ['ignore', 'ignore', 'pipe'] });
  } finally {
    rmSync(workDir, { recursive: true, force: true });
  }

  const outProbe = probeVideo(outPath);
  const chaptersMarkdown = formatChaptersMarkdown(plan.chapters);
  writeFileSync(chaptersMdPath, chaptersMarkdown, 'utf8');

  const splitFiles: string[] = [];
  if (opts.splitDir) {
    const splitDir = resolve(opts.splitDir);
    mkdirSync(splitDir, { recursive: true });
    for (const ch of plan.chapters) {
      const clipPath = join(splitDir, slugifyChapter(ch.index, ch.title));
      execFileSync('ffmpeg', [
        '-y', '-loglevel', 'error',
        '-ss', (ch.startMs / 1000).toFixed(3), '-to', (ch.endMs / 1000).toFixed(3), '-i', outPath,
        '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '20', '-pix_fmt', 'yuv420p', '-movflags', '+faststart', clipPath,
      ], { stdio: ['ignore', 'ignore', 'pipe'] });
      splitFiles.push(clipPath);
    }
  }
  return {
    outPath, chaptersMdPath, durationSec: Number((outProbe.durationMs / 1000).toFixed(2)),
    mode: plan.mode, chapters: plan.chapters, chaptersMarkdown, splitFiles,
  };
}

const USAGE = 'Usage: node scripts/drive/video-slice.ts <raw.mp4> --out <highlights.mp4> [--steps <steps.jsonl>] [--chapters-md <chapters.md>] [--split <dir>] [--noise 0.004] [--min-freeze 1.5] [--max-seconds 120]';

function parseCliArgs(argv: string[]): SliceOptions {
  let rawPath = '', outPath = '', stepsPath: string | undefined, chaptersMdPath: string | undefined, splitDir: string | undefined;
  let noise: number | undefined, minFreezeSec: number | undefined, maxSeconds: number | undefined, fps: number | undefined;
  const need = (flag: string, next: string | undefined): string => {
    if (!next || next.startsWith('--')) throw new Error(`Missing value for ${flag}`);
    return next;
  };
  const needPos = (flag: string, next: string | undefined): number => {
    const val = Number(need(flag, next));
    if (!Number.isFinite(val) || val <= 0) throw new Error(`${flag} must be a positive number`);
    return val;
  };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i]!;
    if (arg === '--out') outPath = need(arg, argv[++i]);
    else if (arg === '--steps') stepsPath = need(arg, argv[++i]);
    else if (arg === '--chapters-md') chaptersMdPath = need(arg, argv[++i]);
    else if (arg === '--split') splitDir = need(arg, argv[++i]);
    else if (arg === '--noise') noise = needPos(arg, argv[++i]);
    else if (arg === '--min-freeze') minFreezeSec = needPos(arg, argv[++i]);
    else if (arg === '--max-seconds') maxSeconds = needPos(arg, argv[++i]);
    else if (arg === '--fps') fps = needPos(arg, argv[++i]);
    else if (!arg.startsWith('-') && !rawPath) rawPath = arg;
    else throw new Error(`Unknown argument: ${arg}`);
  }
  if (!rawPath || !outPath) throw new Error(USAGE);
  return { rawPath, outPath, stepsPath, chaptersMdPath, splitDir, noise, minFreezeSec, maxSeconds, fps };
}

async function main(): Promise<void> {
  const argv = process.argv.slice(2);
  if (argv.includes('--help') || argv.includes('-h')) { console.log(USAGE); return; }
  const res = await sliceVideo(parseCliArgs(argv));
  console.log(`video-slice (${res.mode}): ${res.outPath} (${res.durationSec}s, ${res.chapters.length} chapters)`);
  console.log(`chapters index: ${res.chaptersMdPath}`);
  if (res.splitFiles.length) console.log(`split clips: ${res.splitFiles.length} files in ${dirname(res.splitFiles[0]!)}`);
  if (res.chaptersMarkdown.trim()) console.log('\n' + res.chaptersMarkdown.trim());
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch(err => { console.error(`video-slice error: ${(err as Error).message}`); process.exitCode = 1; });
}

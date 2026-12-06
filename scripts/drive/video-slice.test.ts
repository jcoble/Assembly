import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import {
  buildLinuxCaptureArgs,
  buildMacCaptureArgs,
  parseAvfoundationScreenIndex,
} from './record.ts';
import {
  buildFfmetadata,
  buildFilterGraph,
  enforceMaxDuration,
  escapeFfmetadataValue,
  formatChaptersMarkdown,
  mergeFreezeJitter,
  parseFreezeDetect,
  parseStepsJsonl,
  planActionSlices,
  planFreezeSlices,
  probeVideo,
  sliceVideo,
  slugifyChapter,
} from './video-slice.ts';

test('Kind 1: Mode A plans +1.0s pre-roll, +1.5s post-roll, merges overlap, cuts dead gaps, and bridges >3.5s waits at 8x', () => {
  const steps = parseStepsJsonl([
    JSON.stringify({ index: 1, label: 'Fresh boot', ok: true, startMs: 500, endMs: 2000 }),
    JSON.stringify({ index: 2, label: 'Wait for Claude reply', ok: true, startMs: 3000, endMs: 19000 }),
    JSON.stringify({ index: 3, label: 'Inspect result', ok: false, startMs: 28000, endMs: 29500 }),
  ].join('\n'));

  const plan = planActionSlices(steps, 32000);
  assert.equal(plan.mode, 'steps');

  // Step 1: [0..3000] (pre-roll clamped to 0, post-roll capped at Step 2 start 3000 to avoid duplicate frames).
  // Step 2 (16s > 3.5s): entry [3000..4500] @1x, middle [4500..17500] @8x, exit [17500..20000] @1x.
  // Dead gap [20000..27000] cut cleanly.
  // Step 3: [27000..31000] @1x (pre-roll 28000-1000, post-roll 29500+1500).
  assert.equal(plan.segments.length, 5);
  assert.deepEqual(
    plan.segments.map(s => [s.rawStartMs, s.rawEndMs, s.speed, s.badge ?? null]),
    [
      [0, 3000, 1, null],
      [3000, 4500, 1, null],
      [4500, 17500, 8, '8x waiting...'],
      [17500, 20000, 1, null],
      [27000, 31000, 1, null],
    ],
  );

  // Strictly monotonic raw timestamps — zero duplicated footage.
  for (let i = 1; i < plan.segments.length; i++) {
    assert.ok(plan.segments[i]!.rawStartMs >= plan.segments[i - 1]!.rawEndMs);
  }

  // Output duration: 3.0 + 1.5 + 13.0/8 (1.625) + 2.5 + 4.0 = 12.625s.
  assert.equal(plan.estimatedDurationMs, 12625);
  assert.equal(plan.chapters.length, 3);
  assert.equal(plan.chapters[0]!.title, '1. Fresh boot');
  assert.equal(plan.chapters[1]!.title, '2. Wait for Claude reply');
  assert.equal(plan.chapters[2]!.title, '3. Inspect result (FAIL)');
  assert.equal(plan.chapters[2]!.ok, false);

  const md = formatChaptersMarkdown(plan.chapters);
  assert.equal(md, [
    '- 0:00 — 1. Fresh boot',
    '- 0:03 — 2. Wait for Claude reply',
    '- 0:08 — 3. Inspect result (FAIL)',
    '',
  ].join('\n'));
});

test('Kind 1: hard <=120s cap tightens wait compression first and bounds even extreme all-1x plans', () => {
  // Single huge 1000s wait step: at 8x middle is ~125s > 120s, so auto-tightener raises wait speed > 8x while keeping 1x bookends.
  const longWait = planActionSlices(
    [{ index: 1, label: 'Long build', ok: true, startMs: 0, endMs: 1_000_000 }],
    1_000_000,
    { maxSeconds: 120 },
  );
  assert.ok(longWait.estimatedDurationMs <= 120_000, `expected <=120s, got ${longWait.estimatedDurationMs}ms`);
  const fastSeg = longWait.segments.find(s => s.speed > 1);
  assert.ok(fastSeg && fastSeg.speed > 8);
  assert.equal(longWait.segments[0]!.speed, 1);
  assert.match(fastSeg.badge!, /^\d+x waiting\.\.\.$/);

  // Extreme case: 60 short 3s steps = 180s of 1x footage -> Phase 2 bounds output <= 120s.
  const manySteps = Array.from({ length: 60 }, (_, i) => ({
    index: i + 1, label: `Click ${i + 1}`, ok: true, startMs: i * 3000, endMs: (i + 1) * 3000,
  }));
  const capped = enforceMaxDuration(planActionSlices(manySteps, 180_000, { maxSeconds: 300 }), 120);
  assert.ok(capped.estimatedDurationMs <= 120_000, `expected <=120s, got ${capped.estimatedDurationMs}ms`);
});

test('Kind 1: Mode B parses freezedetect (including EOF freeze), merges <1s jitter blips, and preserves 0.6s/0.4s bookends', () => {
  const stderr = [
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_start: 2.000',
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_duration: 3.000',
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_end: 5.000',
    // 0.4s cursor blink jitter blip from 5.0s to 5.4s -> must merge!
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_start: 5.400',
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_duration: 2.600',
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_end: 8.000',
    // Separate freeze extending to EOF without freeze_end:
    '[freezedetect @ 0x1] lavfi.freezedetect.freeze_start: 12.000',
  ].join('\n');

  const parsed = parseFreezeDetect(stderr, 16_000);
  assert.deepEqual(parsed, [
    { startMs: 2000, endMs: 5000 },
    { startMs: 5400, endMs: 8000 },
    { startMs: 12000, endMs: 16000 },
  ]);

  const merged = mergeFreezeJitter(parsed, 1000);
  assert.deepEqual(merged, [
    { startMs: 2000, endMs: 8000 },
    { startMs: 12000, endMs: 16000 },
  ]);

  const plan = planFreezeSlices(parsed, 16_000);
  assert.equal(plan.mode, 'freezedetect');
  // Active [0..2000] + entry bookend [2000..2600] = [0..2600] @1x (Action 1)
  // Idle middle [2600..7600] @8x ("8x idle")
  // Exit bookend [7600..8000] + active [8000..12000] + entry bookend [12000..12600] = [7600..12600] @1x (Action 2)
  // Idle middle [12600..15600] @8x ("8x idle")
  // Exit bookend [15600..16000] @1x (Action 3)
  assert.deepEqual(
    plan.segments.map(s => [s.rawStartMs, s.rawEndMs, s.speed, s.caption, s.badge ?? null]),
    [
      [0, 2600, 1, 'Action 1', null],
      [2600, 7600, 8, 'Action 1', '8x idle'],
      [7600, 12600, 1, 'Action 2', null],
      [12600, 15600, 8, 'Action 2', '8x idle'],
      [15600, 16000, 1, 'Action 3', null],
    ],
  );
  assert.deepEqual(plan.chapters.map(c => c.title), ['Action 1', 'Action 2', 'Action 3']);
});

test('Kind 1: FFMETADATA1 escaping and drawtext textfile= handle special characters without inline text=', () => {
  const tricky = `1. Check: '100%'; key=val #tag \\ path\nline2`;
  assert.equal(escapeFfmetadataValue(tricky), `1. Check: '100%'\\; key\\=val \\#tag \\\\ path line2`);

  const meta = buildFfmetadata([{ index: 1, title: tricky, startMs: 0, endMs: 4200, ok: true }]);
  assert.match(meta, /^;FFMETADATA1\n\[CHAPTER\]\nTIMEBASE=1\/1000\nSTART=0\nEND=4200\ntitle=/);
  assert.equal(slugifyChapter(2, 'Use Claude Code: 100% ready!'), '02-use-claude-code-100-ready.mp4');

  const plan = planActionSlices(
    [{ index: 1, label: `Prompt: '100%'; a=b`, ok: true, startMs: 0, endMs: 8000 }],
    8000,
  );
  const { filterGraph, textFiles } = buildFilterGraph(plan, {
    tempDir: '/tmp/vslice-unit',
    fps: 15,
    fontFile: '/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf',
  });
  assert.doesNotMatch(filterGraph, /\btext=/, 'must NEVER use inline text= in drawtext');
  assert.match(filterGraph, /textfile=\/tmp\/vslice-unit\/cap-0\.txt:expansion=none/);
  assert.match(filterGraph, /setpts=0\.125\*\(PTS-STARTPTS\)/);
  assert.ok(textFiles.some(f => f.content === `1. Prompt: '100%'; a=b`));
  assert.ok(textFiles.some(f => f.content === '8x waiting...'));
});

test('Kind 1: record.ts Linux/macOS capture arg builders and avfoundation TCC detection', () => {
  const linuxArgs = buildLinuxCaptureArgs('/tmp/raw.mp4', ':99', { fps: 24 });
  assert.ok(linuxArgs.includes('-framerate') && linuxArgs[linuxArgs.indexOf('-framerate') + 1] === '24');
  assert.ok(linuxArgs.includes('-crf') && linuxArgs[linuxArgs.indexOf('-crf') + 1] === '20');
  assert.ok(linuxArgs.includes('-tune') && linuxArgs[linuxArgs.indexOf('-tune') + 1] === 'stillimage');
  assert.ok(linuxArgs.includes('+faststart'));

  const avStderr = [
    '[AVFoundation indev @ 0x1] AVFoundation video devices:',
    '[AVFoundation indev @ 0x1] [0] FaceTime HD Camera',
    '[AVFoundation indev @ 0x1] [2] Capture screen 0',
    '[AVFoundation indev @ 0x1] AVFoundation audio devices:',
    '[AVFoundation indev @ 0x1] [0] Capture screen 0',
  ].join('\n');
  assert.equal(parseAvfoundationScreenIndex(avStderr), '2');
  assert.throws(() => parseAvfoundationScreenIndex('AVFoundation video devices:\n[0] FaceTime\n'), /Screen Recording \(TCC\)/);

  const macArgs = buildMacCaptureArgs('/tmp/mac.mp4', '2', {
    fps: 15, crop: { x: 10, y: 20, w: 855, h: 495 }, scaleFactor: 2,
  });
  assert.ok(macArgs.includes('h264_videotoolbox'));
  assert.ok(macArgs.includes('6M'));
  assert.ok(macArgs.includes('crop=1710:990:20:40'));
});

test('Kind 3: real ffmpeg E2E slices synthetic video with 4s freeze and verifies chapters + compression via ffprobe', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'assembly-vslice-e2e-'));
  try {
    const rawPath = join(dir, 'raw.mp4');
    // Synthetic 6s clip: 1s moving testsrc2 -> 4s static solid color freeze -> 1s moving testsrc2.
    execFileSync('ffmpeg', [
      '-y', '-loglevel', 'error',
      '-f', 'lavfi', '-i', 'testsrc2=s=320x180:r=15:d=1',
      '-f', 'lavfi', '-i', 'color=c=0x1e293b:s=320x180:r=15:d=4',
      '-f', 'lavfi', '-i', 'testsrc2=s=320x180:r=15:d=1',
      '-filter_complex', '[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]',
      '-map', '[v]', '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p', rawPath,
    ]);

    // 1) Mode B (uninstrumented freezedetect): compresses the 4s freeze and embeds chapters.
    const freezeOut = join(dir, 'freeze-highlights.mp4');
    const freezeRes = await sliceVideo({ rawPath, outPath: freezeOut, noise: 0.004, minFreezeSec: 1.5, maxSeconds: 120 });
    assert.equal(freezeRes.mode, 'freezedetect');
    assert.ok(existsSync(freezeOut));
    assert.ok(existsSync(freezeRes.chaptersMdPath));
    const freezeProbe = probeVideo(freezeOut);
    assert.ok(freezeProbe.durationMs < 4500, `expected freeze compression (<4.5s), got ${freezeProbe.durationMs}ms`);
    assert.ok(freezeProbe.chapters.length >= 2, `expected >=2 embedded chapters, got ${freezeProbe.chapters.length}`);

    // 2) Mode A (steps.jsonl with special chars + opt-in --split): verifies safe textfile= drawtext + chapter titles + clips.
    const stepsPath = join(dir, 'steps.jsonl');
    writeFileSync(stepsPath, [
      JSON.stringify({ index: 1, label: `Boot: '100%'; a=b`, ok: true, startMs: 0, endMs: 1000 }),
      JSON.stringify({ index: 2, label: 'Wait for reply', ok: true, startMs: 1000, endMs: 5200 }),
      JSON.stringify({ index: 3, label: 'Done #ok', ok: true, startMs: 5200, endMs: 6000 }),
    ].join('\n') + '\n');
    const stepOut = join(dir, 'steps-highlights.mp4');
    const splitDir = join(dir, 'clips');
    const stepRes = await sliceVideo({ rawPath, outPath: stepOut, stepsPath, splitDir, maxSeconds: 120 });
    assert.equal(stepRes.mode, 'steps');
    const stepProbe = probeVideo(stepOut);
    assert.ok(stepProbe.durationMs > 1500 && stepProbe.durationMs < 5500, `got ${stepProbe.durationMs}ms`);
    assert.equal(stepProbe.chapters.length, 3);
    assert.equal(stepProbe.chapters[0]!.title, `1. Boot: '100%'; a=b`);
    assert.equal(stepProbe.chapters[2]!.title, '3. Done #ok');
    assert.equal(stepRes.splitFiles.length, 3);
    for (const clip of stepRes.splitFiles) assert.ok(existsSync(clip));
    assert.match(readFileSync(stepRes.chaptersMdPath, 'utf8'), /^- 0:00 — 1\. Boot: '100%'; a=b/m);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

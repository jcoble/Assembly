import assert from 'node:assert/strict';
import test from 'node:test';
import {
  RUN_OUTPUT_TAIL_CHARS,
  RUN_OUTPUT_TAIL_LINES,
  appendOutputTail
} from './runOutputTail.ts';

test('appendOutputTail enforces the 200-line ceiling under large multi-line output', () => {
  const batch = Array.from({ length: 350 }, (_, index) => `line-${index}`).join('\n');
  const tail = appendOutputTail([], batch);
  assert.equal(tail.length, RUN_OUTPUT_TAIL_LINES);
  assert.equal(tail[0], 'line-150');
  assert.equal(tail[tail.length - 1], 'line-349');
});

test('appendOutputTail enforces the 64 KiB character ceiling when one line grows without newlines', () => {
  const huge = 'x'.repeat(RUN_OUTPUT_TAIL_CHARS + 4096) + 'END';
  const tail = appendOutputTail([], huge);
  assert.equal(tail.join('\n').length, RUN_OUTPUT_TAIL_CHARS);
  assert.equal(tail[tail.length - 1].endsWith('END'), true);
});

test('appendOutputTail stitches mid-line chunks and strips ANSI CSI and OSC escape sequences', () => {
  let tail = appendOutputTail([], '\u001b]0;dev server\u0007\u001b[32mready');
  tail = appendOutputTail(tail, ' on \u001b[1m:5173\u001b[0m\r\nsecond');
  tail = appendOutputTail(tail, ' line');
  assert.deepEqual(tail, ['ready on :5173', 'second line']);
});

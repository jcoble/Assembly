import assert from 'node:assert/strict';
import test from 'node:test';
import { changedFileTree, splitDiffByFile, splitRows, unifiedRows } from './diffRows.ts';
import { parseUnifiedDiff } from './parseUnifiedDiff.ts';

test('parseUnifiedDiff + unifiedRows keep multi-section Staged/Working tree diffs non-expandable and expand single-section gaps from fullLines', () => {
  const combined = [
    '## Staged',
    'diff --git a/a.ts b/a.ts',
    '--- a/a.ts',
    '+++ b/a.ts',
    '@@ -3,2 +3,2 @@',
    '-old3',
    '+staged3',
    ' ctx4',
    '',
    '## Working tree',
    'diff --git a/a.ts b/a.ts',
    '--- a/a.ts',
    '+++ b/a.ts',
    '@@ -3,2 +3,2 @@',
    '-staged3',
    '+work3',
    ' ctx4'
  ].join('\n');

  const multi = parseUnifiedDiff(combined);
  assert.equal(multi.sections.length, 2);
  const multiRows = unifiedRows(multi, ['l1', 'l2', 'work3', 'ctx4'], new Set(['0:0']), true);
  const multiGaps = multiRows.filter((row) => row.kind === 'gap');
  assert.ok(multiGaps.length >= 2);
  assert.ok(multiGaps.every((gap) => !gap.expandable));

  const single = parseUnifiedDiff([
    'diff --git a/a.ts b/a.ts',
    '--- a/a.ts',
    '+++ b/a.ts',
    '@@ -3,1 +3,1 @@',
    '-old3',
    '+new3'
  ].join('\n'));
  const expanded = unifiedRows(single, ['line1', 'line2', 'new3', 'line4'], new Set(['0:0', '0:1']), false);
  const texts = expanded.filter((r) => r.kind === 'line').map((r) => r.line.text);
  assert.deepEqual(texts, ['line1', 'line2', 'old3', 'new3', 'line4']);
});

test('splitRows aligns \\ No newline notes to the side that lacked a newline', () => {
  const parsed = parseUnifiedDiff([
    '@@ -1,1 +1,2 @@',
    '-alpha',
    '\\ No newline at end of file',
    '+alpha',
    '+beta'
  ].join('\n'));
  const rows = unifiedRows(parsed, null, new Set(), false);
  const pairs = splitRows(rows).filter((r) => r.kind === 'pair');

  assert.equal(pairs[0].left?.text, 'alpha');
  assert.equal(pairs[0].right?.text, 'alpha');
  assert.equal(pairs[1].left?.kind, 'note');
  assert.equal(pairs[1].right, null);
  assert.equal(pairs[2].left, null);
  assert.equal(pairs[2].right?.text, 'beta');
});

test('changedFileTree collapses single-child folder chains and splitDiffByFile splits binary + rename chunks', () => {
  const tree = changedFileTree(['src/lib/git/a.ts', 'src/lib/git/b.ts', 'README.md']);
  assert.equal(tree[0].kind, 'folder');
  assert.equal(tree[0].name, 'src/lib/git');
  assert.equal(tree[1].path, 'src/lib/git/a.ts');
  assert.equal(tree[3].path, 'README.md');

  const multiFile = [
    'diff --git a/img.png b/img.png',
    'Binary files a/img.png and b/img.png differ',
    'diff --git a/old.ts b/new.ts',
    'rename from old.ts',
    'rename to new.ts'
  ].join('\n');
  const split = splitDiffByFile(multiFile);
  assert.equal(split.length, 2);
  assert.equal(split[0].isBinary, true);
  assert.equal(split[1].status, 'renamed');
  assert.equal(split[1].relativePath, 'new.ts');
});

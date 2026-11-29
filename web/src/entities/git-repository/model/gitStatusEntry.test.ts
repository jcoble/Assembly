import assert from 'node:assert/strict';
import test from 'node:test';
import { combineStagedAndUnstagedDiff, mapGitChangedFileDto } from './gitStatusEntry.ts';

test('mapGitChangedFileDto maps conflicts to U in both staged and unstaged status and preserves raw dto', () => {
  const dto = { path: 'src/conflict.ts', index: 'U', worktree: 'U', revision: 'abc' };
  const mapped = mapGitChangedFileDto(dto);

  assert.equal(mapped.badge, 'U');
  assert.equal(mapped.status, 'conflicted');
  assert.equal(mapped.indexStatus, 'conflicted');
  assert.equal(mapped.worktreeStatus, 'conflicted');
  assert.equal(mapped.raw, dto);

  const partialConflict = mapGitChangedFileDto({ path: 'src/a.ts', index: 'A', worktree: 'U' });
  assert.equal(partialConflict.badge, 'U');
  assert.equal(partialConflict.indexStatus, 'conflicted');
  assert.equal(partialConflict.worktreeStatus, 'conflicted');
});

test('combineStagedAndUnstagedDiff emits section headers only when both sides exist', () => {
  assert.equal(combineStagedAndUnstagedDiff('diff1\n', null), 'diff1');
  assert.equal(combineStagedAndUnstagedDiff('', 'diff2\n'), 'diff2');
  assert.equal(
    combineStagedAndUnstagedDiff('diff1\n', 'diff2\n'),
    '## Staged\ndiff1\n\n## Working tree\ndiff2'
  );
});

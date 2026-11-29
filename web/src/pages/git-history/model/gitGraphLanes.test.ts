import assert from 'node:assert/strict';
import test from 'node:test';
import { assignGitGraphLanes, gitGraphRowLanesBelow } from './gitGraphLanes.ts';

test('assignGitGraphLanes handles octopus merges, lane rejoins, duplicate/blank SHAs, and root vs truncated commits', () => {
  const layout = assignGitGraphLanes([
    { sha: '', parentShas: ['a'] },
    { sha: 'merge', parentShas: ['main1', 'feat1', 'feat2'] },
    { sha: 'merge', parentShas: ['main1'] }, // duplicate dropped
    { sha: 'feat2', parentShas: ['base'] },
    { sha: 'feat1', parentShas: ['base'] },
    { sha: 'main1', parentShas: ['base'] },
    { sha: 'base', parentShas: [] }
  ]);

  assert.equal(layout.rows.length, 5);
  assert.equal(layout.laneCount, 3);

  const [mergeRow, feat2Row, feat1Row, main1Row, baseRow] = layout.rows;
  assert.equal(mergeRow.isMerge, true);
  assert.equal(mergeRow.lane, 0);
  assert.deepEqual(gitGraphRowLanesBelow(mergeRow), [0, 1, 2]);

  // feat2 claims 'base' in its lane, feat1 and main1 rejoin that existing 'base' lane instead of leaking columns.
  assert.equal(feat2Row.lane, 2);
  assert.equal(feat1Row.lane, 1);
  assert.ok(feat1Row.edges.some((e) => e.kind === 'parent' && e.fromLane === 1 && e.toLane === 2));
  assert.equal(main1Row.lane, 0);
  assert.ok(main1Row.edges.some((e) => e.kind === 'parent' && e.fromLane === 0 && e.toLane === 2));

  assert.equal(baseRow.lane, 2);
  assert.equal(baseRow.isRoot, true);
  assert.equal(baseRow.continuesBelow, false);
  assert.deepEqual(gitGraphRowLanesBelow(baseRow), []);
});

test('assignGitGraphLanes marks truncated history commits as continuesBelow without root flag', () => {
  const layout = assignGitGraphLanes([
    { sha: 'tip', parentShas: ['unloaded-parent'] }
  ]);

  assert.equal(layout.rows.length, 1);
  assert.equal(layout.rows[0].isRoot, false);
  assert.equal(layout.rows[0].continuesBelow, true);
  assert.deepEqual(gitGraphRowLanesBelow(layout.rows[0]), [0]);
});

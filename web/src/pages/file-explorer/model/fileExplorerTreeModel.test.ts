import assert from 'node:assert/strict';
import test from 'node:test';
import {
  FILE_TREE_OVERSCAN_ROWS,
  FILE_TREE_ROW_HEIGHT,
  windowFileTreeNodes,
  type FileTreeNode
} from './fileExplorerTreeModel.ts';

function makeLargeTree(count: number): FileTreeNode[] {
  const nodes: FileTreeNode[] = [];
  for (let i = 0; i < count; i += 1) {
    nodes.push({
      path: `/repo/dir/file-${i}.ts`,
      relativePath: `dir/file-${i}.ts`,
      name: `file-${i}.ts`,
      parentPath: '/repo/dir',
      depth: 1,
      isDirectory: false,
      childCount: 0,
      ignored: false,
      excluded: false
    });
  }
  return nodes;
}

test('windowFileTreeNodes slices large 5000-node trees cleanly with exact spacer math and clamped scroll bounds', () => {
  const nodes = makeLargeTree(5_000);
  const viewportHeight = 420;
  const expectedTotalHeight = 5_000 * FILE_TREE_ROW_HEIGHT;

  const midScrollTop = 2_500 * FILE_TREE_ROW_HEIGHT;
  const mid = windowFileTreeNodes(nodes, midScrollTop, viewportHeight);
  assert.equal(mid.totalHeight, expectedTotalHeight);
  assert.equal(mid.startIndex, 2_500 - FILE_TREE_OVERSCAN_ROWS);
  assert.equal(
    mid.topSpacerHeight + mid.nodes.length * FILE_TREE_ROW_HEIGHT + mid.bottomSpacerHeight,
    expectedTotalHeight,
    'top spacer + rendered rows + bottom spacer must equal totalHeight'
  );
  assert.ok(mid.nodes.length < 40, 'virtualized window must render only viewport + overscan rows');

  const top = windowFileTreeNodes(nodes, -500, viewportHeight);
  assert.equal(top.startIndex, 0);
  assert.equal(top.topSpacerHeight, 0);

  const bottom = windowFileTreeNodes(nodes, expectedTotalHeight + 9_999, viewportHeight);
  assert.equal(bottom.endIndex, nodes.length);
  assert.equal(bottom.bottomSpacerHeight, 0);
  assert.equal(
    bottom.topSpacerHeight + bottom.nodes.length * FILE_TREE_ROW_HEIGHT + bottom.bottomSpacerHeight,
    expectedTotalHeight
  );
});

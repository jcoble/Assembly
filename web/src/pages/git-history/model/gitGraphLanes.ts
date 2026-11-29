/**
 * gitGraphLanes.ts — which column each commit is drawn in, and which lines run
 * through its row. PURE: no state, no backend, no DOM, no dates.
 */

export interface GitGraphLaneCommit {
  sha: string;
  parentShas: readonly string[];
}

export type GitGraphLaneEdgeKind = 'child' | 'parent' | 'passing';

export interface GitGraphLaneEdge {
  kind: GitGraphLaneEdgeKind;
  fromLane: number;
  toLane: number;
}

export interface GitGraphLaneRow {
  sha: string;
  lane: number;
  edges: GitGraphLaneEdge[];
  laneCount: number;
  isMerge: boolean;
  isRoot: boolean;
  continuesBelow: boolean;
}

export interface GitGraphLaneLayout {
  rows: GitGraphLaneRow[];
  laneCount: number;
}

function claimLane(lanes: (string | null)[], sha: string | null): number {
  const free = lanes.indexOf(null);
  if (free >= 0) {
    lanes[free] = sha;
    return free;
  }
  lanes.push(sha);
  return lanes.length - 1;
}

export function assignGitGraphLanes(commits: readonly GitGraphLaneCommit[]): GitGraphLaneLayout {
  const rows: GitGraphLaneRow[] = [];
  const lanes: (string | null)[] = [];
  const seen = new Set<string>();
  let laneCount = 0;

  for (const commit of commits) {
    const sha = (commit?.sha ?? '').trim();
    if (sha === '' || seen.has(sha)) continue;
    seen.add(sha);

    const parents: string[] = [];
    for (const raw of commit.parentShas ?? []) {
      const parent = (raw ?? '').trim();
      if (parent !== '' && !parents.includes(parent)) parents.push(parent);
    }

    const waiting = lanes.indexOf(sha);
    const lane = waiting >= 0 ? waiting : claimLane(lanes, sha);
    const edges: GitGraphLaneEdge[] = [];

    for (let index = 0; index < lanes.length; index += 1) {
      if (index === lane || lanes[index] === null) continue;
      edges.push({ kind: 'passing', fromLane: index, toLane: index });
    }

    if (waiting >= 0) edges.push({ kind: 'child', fromLane: lane, toLane: lane });

    if (parents.length === 0) {
      lanes[lane] = null;
    } else {
      const [firstParent, ...otherParents] = parents;
      const alreadyWaiting = lanes.findIndex(
        (value, index) => index !== lane && value === firstParent
      );
      if (alreadyWaiting >= 0) {
        lanes[lane] = null;
        edges.push({ kind: 'parent', fromLane: lane, toLane: alreadyWaiting });
      } else {
        lanes[lane] = firstParent;
        edges.push({ kind: 'parent', fromLane: lane, toLane: lane });
      }

      for (const parent of otherParents) {
        const existing = lanes.indexOf(parent);
        const parentLane = existing >= 0 ? existing : claimLane(lanes, parent);
        edges.push({ kind: 'parent', fromLane: lane, toLane: parentLane });
      }
    }

    edges.sort((left, right) => left.fromLane - right.fromLane);

    const rowLaneCount = edges.reduce(
      (widest, edge) => Math.max(widest, edge.fromLane + 1, edge.toLane + 1),
      lane + 1
    );
    laneCount = Math.max(laneCount, rowLaneCount);

    rows.push({
      sha,
      lane,
      edges,
      laneCount: rowLaneCount,
      isMerge: parents.length > 1,
      isRoot: parents.length === 0,
      continuesBelow: parents.length > 0
    });
  }

  return { rows, laneCount };
}

export function gitGraphRowLanesBelow(row: GitGraphLaneRow): number[] {
  const lanes = new Set<number>();
  for (const edge of row.edges) {
    if (edge.kind === 'passing' || edge.kind === 'parent') lanes.add(edge.toLane);
  }
  return [...lanes].sort((left, right) => left - right);
}

export function gitGraphLaneX(lane: number, spacing: number, offset: number): number {
  return offset + lane * spacing;
}

export function gitGraphLaneWidth(laneCount: number, spacing: number, offset: number): number {
  if (laneCount <= 0) return 0;
  return offset * 2 + (laneCount - 1) * spacing;
}

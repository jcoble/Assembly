<script lang="ts">
  import { backendClockStore, formatLastActivity } from '@/shared/lib';
  import { Chip } from '@/shared/ui/chip';
  import { gitGraphLaneX, type GitGraphLaneRow } from '../model/gitGraphLanes';
  import type { GitGraphCommitRow } from '../model/gitGraphViewModel';

  const ROW_HEIGHT = 24;
  const LANE_SPACING = 12;
  const LANE_OFFSET = 10;

  const LANE_COLORS = [
    'var(--color-accent)',
    'var(--color-good)',
    'var(--color-attention)',
    'var(--color-bad)',
    'var(--color-live)',
    'var(--color-text-2)'
  ];

  interface Props {
    commit: GitGraphCommitRow;
    lane: GitGraphLaneRow | undefined;
    drawnLanes: number;
    graphWidth: number;
    expanded: boolean;
    onToggle: (sha: string, isMerge: boolean) => void;
    onContextMenu: (sha: string, isMerge: boolean, expanded: boolean, event: MouseEvent) => void;
  }

  let {
    commit,
    lane,
    drawnLanes,
    graphWidth,
    expanded,
    onToggle,
    onContextMenu
  }: Props = $props();

  function laneColor(index: number): string {
    return LANE_COLORS[index % LANE_COLORS.length];
  }

  function laneX(index: number): number {
    return gitGraphLaneX(Math.min(index, Math.max(drawnLanes - 1, 0)), LANE_SPACING, LANE_OFFSET);
  }

  function edgePath(kind: 'child' | 'parent' | 'passing', fromLane: number, toLane: number): string {
    const x1 = laneX(fromLane);
    const x2 = laneX(toLane);
    const middle = ROW_HEIGHT / 2;

    if (kind === 'passing') return `M ${x1} 0 L ${x1} ${ROW_HEIGHT}`;
    if (kind === 'child') return `M ${x1} 0 L ${x2} ${middle}`;
    if (x1 === x2) return `M ${x1} ${middle} L ${x1} ${ROW_HEIGHT}`;
    return `M ${x1} ${middle} C ${x1} ${middle + 7}, ${x2} ${ROW_HEIGHT - 7}, ${x2} ${ROW_HEIGHT}`;
  }

  function committedOn(committedAt: string): string {
    const when = new Date(committedAt);
    if (Number.isNaN(when.getTime())) return committedAt;
    return when.toLocaleString(undefined, {
      day: '2-digit',
      month: 'short',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit'
    });
  }

  function whenCommitted(committedAt: string): string {
    return formatLastActivity(committedAt, backendClockStore.nowMs);
  }

  function branchChips(refs: { headLabels: string[]; branchLabels: string[] }): string[] {
    return refs.branchLabels.filter(
      (label) => !refs.headLabels.some((head) => head.includes(label))
    );
  }
</script>

<button
  type="button"
  class="row commit-row"
  class:open={expanded}
  style="--graph-width: {graphWidth}px"
  title={commit.detailLabel}
  aria-expanded={expanded}
  onclick={() => onToggle(commit.sha, lane?.isMerge ?? false)}
  oncontextmenu={(event) => onContextMenu(commit.sha, lane?.isMerge ?? false, expanded, event)}
>
  <svg class="graph" width={graphWidth} height={ROW_HEIGHT} aria-hidden="true">
    {#if lane}
      {#each lane.edges as edge, edgeIndex (edgeIndex)}
        <path
          d={edgePath(edge.kind, edge.fromLane, edge.toLane)}
          fill="none"
          stroke={laneColor(edge.kind === 'child' ? edge.toLane : edge.fromLane)}
          stroke-width="1.5"
          stroke-linecap="round"
          opacity="0.8"
        />
      {/each}
      <circle
        cx={laneX(lane.lane)}
        cy={ROW_HEIGHT / 2}
        r={lane.isMerge ? 3 : 3.5}
        fill={lane.isMerge ? 'var(--color-bg)' : laneColor(lane.lane)}
        stroke={laneColor(lane.lane)}
        stroke-width="1.5"
      />
    {/if}
  </svg>

  <span class="message">
    {#each commit.refs.headLabels as label (label)}
      <Chip tone="neutral" class="max-w-[220px] truncate">{label}</Chip>
    {/each}
    {#each branchChips(commit.refs) as label (label)}
      <Chip tone="neutral" class="max-w-[220px] truncate">{label}</Chip>
    {/each}
    {#each commit.refs.remoteLabels as label (label)}
      <Chip tone="count" class="max-w-[220px] truncate">{label}</Chip>
    {/each}
    {#each commit.refs.tagLabels as label (label)}
      <Chip tone="attention" class="max-w-[220px] truncate">{label}</Chip>
    {/each}
    <span class="subject">{commit.subject || '(no message)'}</span>
  </span>
  <span class="date right" title={whenCommitted(commit.committedAt)}>
    {committedOn(commit.committedAt)}
  </span>
  <span class="author">{commit.author}</span>
  <span class="hash">{commit.shortSha}</span>
</button>

<style>
  .row {
    display: grid;
    grid-template-columns: var(--graph-width, 40px) minmax(0, 1fr) 156px 140px 78px;
    align-items: center;
    column-gap: 10px;
    width: 100%;
    padding: 0 10px 0 0;
    text-align: left;
    content-visibility: auto;
    contain-intrinsic-size: auto 24px;
  }

  .right {
    text-align: right;
  }

  .commit-row {
    height: 24px;
    border: none;
    background: transparent;
    color: inherit;
    cursor: pointer;
  }

  .commit-row:hover {
    background: var(--color-hover);
  }

  .commit-row.open {
    background: var(--color-selected);
  }

  .commit-row:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: -2px;
  }

  .graph {
    display: block;
    overflow: visible;
  }

  .message {
    display: flex;
    align-items: center;
    gap: 5px;
    min-width: 0;
    overflow: hidden;
  }

  .subject {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 13px;
    line-height: 17px;
    color: var(--color-text);
  }

  .date,
  .author,
  .hash {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 12px;
    line-height: 16px;
    color: var(--color-text-2);
  }

  .date {
    font-variant-numeric: tabular-nums;
  }

  .hash {
    font-variant-numeric: tabular-nums;
    font-family: var(--font-mono, ui-monospace, monospace);
    color: var(--color-text-3);
  }
</style>

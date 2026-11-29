<script lang="ts">
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import { onDestroy, untrack } from 'svelte';
  import {
    COMMIT_HISTORY_LIMIT,
    canLoadMoreGitHistory,
    commitFilesEntry,
    describeCommitFiles,
    describeGitHistoryCount,
    describeGitHistoryFooter,
    gitCommitFilesView,
    isCommitExpanded,
    isUnreadableGitPath,
    splitRepositoryPath,
    summarizeCommitFiles,
    type GitCommitFileEntry,
    type GitCommitFilesService,
    type GitCommitFilesState,
    type GitPanelState,
    type GitRepositoryService
  } from '@/entities/git-repository';
  import { backendClockStore, cn, formatLastActivity } from '@/shared/lib';
  import { buttonVariants } from '@/shared/ui/button';
  import * as Collapsible from '@/shared/ui/collapsible';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    assignGitGraphLanes,
    gitGraphLaneWidth,
    gitGraphLaneX,
    gitGraphRowLanesBelow,
    type GitGraphLaneRow
  } from '../model/gitGraphLanes';
  import { buildGitCommitGraphRows } from '../model/gitGraphViewModel';

  interface Props {
    panel: GitPanelState;
    service: GitRepositoryService;
    commitFiles: GitCommitFilesService;
    files: GitCommitFilesState;
    onShowDiff?: () => void;
  }
  let { panel, service, commitFiles, files, onShowDiff }: Props = $props();

  let open = $state(true);
  let surfaceKey = '';
  const interaction = $derived(gitCommitFilesView(files));

  function releaseHistorySurface(): void {
    if (surfaceKey === '') return;
    surfaceKey = '';
    service.releaseHistorySurface();
  }

  $effect(() => {
    const key = panel.targetKey;
    if (!key) {
      untrack(() => releaseHistorySurface());
      return;
    }
    if (key === surfaceKey) return;
    untrack(() => {
      releaseHistorySurface();
      surfaceKey = key;
      void service.ensureHistorySurface();
    });
  });

  onDestroy(() => releaseHistorySurface());

  const ROW_HEIGHT = 40;
  const LANE_SPACING = 12;
  const LANE_OFFSET = 9;
  const MAX_DRAWN_LANES = 6;

  const LANE_COLORS = [
    'var(--color-accent)',
    'var(--color-good)',
    'var(--color-attention)',
    'var(--color-bad)',
    'var(--color-live)',
    'var(--color-text-2)'
  ];

  const commits = $derived(buildGitCommitGraphRows(panel.history));
  const layout = $derived(assignGitGraphLanes(panel.history));
  const historyCount = $derived(describeGitHistoryCount(panel));
  const historyFooter = $derived(describeGitHistoryFooter(panel));
  const canLoadMore = $derived(canLoadMoreGitHistory(panel));
  const drawnLanes = $derived(Math.min(layout.laneCount, MAX_DRAWN_LANES));
  const graphWidth = $derived(
    Math.max(gitGraphLaneWidth(drawnLanes, LANE_SPACING, LANE_OFFSET), LANE_OFFSET * 2)
  );

  function laneColor(lane: number): string {
    return LANE_COLORS[lane % LANE_COLORS.length];
  }

  function laneX(lane: number): number {
    return gitGraphLaneX(Math.min(lane, Math.max(drawnLanes - 1, 0)), LANE_SPACING, LANE_OFFSET);
  }

  function edgePath(kind: 'child' | 'parent' | 'passing', fromLane: number, toLane: number): string {
    const x1 = laneX(fromLane);
    const x2 = laneX(toLane);
    const middle = ROW_HEIGHT / 2;

    if (kind === 'passing') return `M ${x1} 0 L ${x1} ${ROW_HEIGHT}`;
    if (kind === 'child') return `M ${x1} 0 L ${x2} ${middle}`;
    if (x1 === x2) return `M ${x1} ${middle} L ${x1} ${ROW_HEIGHT}`;
    return `M ${x1} ${middle} C ${x1} ${middle + 10}, ${x2} ${ROW_HEIGHT - 12}, ${x2} ${ROW_HEIGHT}`;
  }

  function whenCommitted(committedAt: string): string {
    return formatLastActivity(committedAt, backendClockStore.nowMs);
  }

  function toggleCommit(row: GitGraphLaneRow): void {
    commitFiles.activate(panel.target);
    void commitFiles.toggleCommit(row.sha, row.isMerge);
  }

  async function pickFile(sha: string, file: GitCommitFileEntry): Promise<void> {
    commitFiles.activate(panel.target);
    const read = commitFiles.selectCommitFile(sha, file);
    onShowDiff?.();
    await read;
  }

  function branchPills(refs: { headLabels: string[]; branchLabels: string[] }): string[] {
    return refs.branchLabels.filter(
      (label) => !refs.headLabels.some((head) => head.includes(label))
    );
  }

  function badgeTone(badge: string): string {
    if (badge === 'A') return 'text-[var(--color-good)]';
    if (badge === 'D') return 'text-[var(--color-bad)]';
    if (badge === 'R' || badge === 'C') return 'text-[var(--color-accent)]';
    return 'text-[var(--color-attention)]';
  }

  const PILL =
    'min-w-[3em] max-w-[45%] truncate rounded-[4px] px-1 text-[12px] leading-[16px]';
</script>

<section
  class={cn('flex min-h-0 flex-col border-t border-[var(--color-border)]', open ? 'flex-1' : 'shrink-0')}
>
  <div class="flex shrink-0 items-center gap-1 px-2 py-1">
    <button
      type="button"
      class="flex min-w-0 flex-1 items-center gap-1 text-left text-[12px] tracking-[0.06em]
             text-[var(--color-text-2)] uppercase transition-colors
             hover:text-[var(--color-text)] focus-visible:ring-3 focus-visible:ring-ring/50
             outline-none"
      aria-expanded={open}
      onclick={() => (open = !open)}
    >
      {#if open}
        <ChevronDown class="size-3 shrink-0" aria-hidden="true" />
      {:else}
        <ChevronRight class="size-3 shrink-0" aria-hidden="true" />
      {/if}
      <span>Commits</span>
      <span class="ml-auto normal-case text-[var(--color-text-3)]" title={historyFooter}>
        {historyCount}
      </span>
    </button>
    <button
      type="button"
      class="flex size-5 shrink-0 items-center justify-center rounded-[4px]
             text-[var(--color-text-2)] transition-colors hover:bg-[var(--color-elevated)]
             hover:text-[var(--color-text)] focus-visible:ring-3 focus-visible:ring-ring/50
             outline-none disabled:opacity-45"
      aria-label="Read the commit history again"
      title="Read the commit history again"
      disabled={!panel.activated || panel.historyLoading}
      onclick={() => void service.refreshHistory()}
    >
      {#if panel.historyLoading}
        <WorkingSpinner size={12} />
      {:else}
        <RefreshCw class="size-3" aria-hidden="true" />
      {/if}
    </button>
  </div>

  {#if open}
    <div class="flex min-h-0 flex-1 flex-col overflow-y-auto pb-2">
      {#if panel.historyError && commits.length === 0}
        <p class="px-2 py-1 text-[13px] leading-[18px] text-[var(--color-bad)]">
          {panel.historyError}
        </p>
      {:else if panel.historyLoading && commits.length === 0}
        <p class="px-2 py-1 text-[13px] leading-[18px] text-[var(--color-text-2)]">
          <WorkingSpinner size={12} /> Reading the commit history…
        </p>
      {:else if commits.length === 0}
        <p class="px-2 py-1 text-[13px] leading-[18px] text-[var(--color-text-2)]">No commits yet.</p>
      {:else}
        {#each commits as commit, index (commit.sha)}
          {@const row = layout.rows[index]}
          {@const entry = commitFilesEntry(files, commit.sha)}
          {@const expanded = isCommitExpanded(files, commit.sha)}
          {@const sentence = describeCommitFiles(entry, row?.isMerge ?? false)}
          <Collapsible.Root
            open={expanded}
            onOpenChange={() => row && toggleCommit(row)}
            class="border-b border-[var(--color-border)]/45 last:border-b-0"
          >
            <Collapsible.Trigger
              class={cn(
                'flex w-full items-stretch gap-1.5 pr-2 text-left transition-colors',
                'hover:bg-[var(--color-elevated)] focus-visible:ring-3 focus-visible:ring-ring/50',
                'outline-none',
                expanded && 'bg-[var(--color-elevated)]'
              )}
              title={commit.detailLabel}
            >
              <svg
                class="shrink-0"
                width={graphWidth}
                height={ROW_HEIGHT}
                viewBox="0 0 {graphWidth} {ROW_HEIGHT}"
                aria-hidden="true"
              >
                {#if row}
                  {#each row.edges as edge, edgeIndex (edgeIndex)}
                    <path
                      d={edgePath(edge.kind, edge.fromLane, edge.toLane)}
                      fill="none"
                      stroke={laneColor(edge.kind === 'child' ? edge.toLane : edge.fromLane)}
                      stroke-width="1.5"
                      stroke-linecap="round"
                      opacity="0.75"
                    />
                  {/each}
                  <circle
                    cx={laneX(row.lane)}
                    cy={ROW_HEIGHT / 2}
                    r={row.isMerge ? 3 : 3.5}
                    fill={row.isMerge ? 'var(--color-bg)' : laneColor(row.lane)}
                    stroke={laneColor(row.lane)}
                    stroke-width="1.5"
                  />
                {/if}
              </svg>

              <span class="flex min-w-0 flex-1 flex-col justify-center py-[3px]">
                <span class="flex min-w-0 items-center gap-1">
                  {#each commit.refs.headLabels as label (label)}
                    <span class="{PILL} bg-[var(--color-live-bg)] text-[var(--color-live)]">
                      {label}
                    </span>
                  {/each}
                  {#each branchPills(commit.refs) as label (label)}
                    <span class="{PILL} bg-[var(--color-elevated)] text-[var(--color-text-2)]">
                      {label}
                    </span>
                  {/each}
                  {#each commit.refs.tagLabels as label (label)}
                    <span class="{PILL} bg-[var(--color-attention-bg)] text-[var(--color-attention)]">
                      {label}
                    </span>
                  {/each}
                  <span class="min-w-[50%] truncate text-[13px] leading-[17px]">
                    {commit.subject || '(no message)'}
                  </span>
                </span>
                <span class="truncate text-[12px] leading-[15px] text-[var(--color-text-3)]">
                  {commit.shortSha} · {commit.author} · {whenCommitted(commit.committedAt)}
                  {#if row?.isMerge}· merge{/if}
                </span>
              </span>
            </Collapsible.Trigger>

            <Collapsible.Content>
              <div class="relative flex flex-col pb-1">
                {#if row}
                  {#each gitGraphRowLanesBelow(row) as lane (lane)}
                    <span
                      class="pointer-events-none absolute top-0 bottom-0 w-px opacity-75"
                      style="left: {laneX(lane) - 0.5}px; background: {laneColor(lane)}"
                      aria-hidden="true"
                    ></span>
                  {/each}
                {/if}

                <div class="flex flex-col" style="padding-left: {graphWidth + 6}px">
                  {#if sentence}
                    <p class="py-1 pr-2 text-[12px] leading-[16px] text-[var(--color-text-2)]">
                      {sentence}
                    </p>
                  {:else}
                    <p class="py-0.5 pr-2 text-[12px] leading-[16px] text-[var(--color-text-3)]">
                      {summarizeCommitFiles(entry.files)} in this commit
                    </p>
                    {#each entry.files as file (file.relativePath)}
                      {@const parts = splitRepositoryPath(file.relativePath)}
                      {@const unreadable = isUnreadableGitPath(file.relativePath)}
                      {@const chosen =
                        interaction.selectedCommitSha === commit.sha &&
                        interaction.selectedRelativePath === file.relativePath}
                      <button
                        type="button"
                        class={cn(
                          'flex w-full items-center gap-1.5 rounded-[4px] py-[3px] pr-1.5 pl-1',
                          'text-left transition-colors hover:bg-[var(--color-elevated)]',
                          'focus-visible:ring-3 focus-visible:ring-ring/50 outline-none',
                          chosen && 'bg-[var(--color-elevated)]',
                          unreadable && 'opacity-70'
                        )}
                        title={unreadable
                          ? 'This file has a name git could not print in plain letters.'
                          : `${file.relativePath} — ${file.status}`}
                        onclick={() => void pickFile(commit.sha, file)}
                      >
                        <span class="shrink-0 truncate text-[13px] leading-[17px]">
                          {parts.name}
                        </span>
                        {#if parts.folder}
                          <span
                            class="min-w-0 truncate text-[12px] leading-[16px] text-[var(--color-text-3)]"
                          >
                            {parts.folder}
                          </span>
                        {/if}
                        <span
                          class={cn(
                            'ml-auto w-3 shrink-0 text-center text-[12px] leading-[16px] font-medium',
                            badgeTone(file.badge)
                          )}
                        >
                          {file.badge || '·'}
                        </span>
                      </button>
                    {/each}
                  {/if}
                </div>
              </div>
            </Collapsible.Content>
          </Collapsible.Root>
        {/each}

        <div class="flex shrink-0 flex-col gap-1 px-2 pt-1.5">
          {#if panel.historyError}
            <p class="text-[12px] leading-[16px] text-[var(--color-bad)]">{panel.historyError}</p>
          {/if}
          <p class="text-[12px] leading-[16px] text-[var(--color-text-2)]">{historyFooter}</p>
          {#if canLoadMore || panel.historyLoadingMore}
            <button
              type="button"
              class={cn(
                buttonVariants({ variant: 'secondary', size: 'xs' }),
                'w-full text-[12px] font-normal'
              )}
              disabled={!canLoadMore}
              title="Read another {COMMIT_HISTORY_LIMIT} commits further back in this branch's history"
              onclick={() => void service.loadMoreHistory()}
            >
              {#if panel.historyLoadingMore}
                <WorkingSpinner size={12} /> Reading older commits…
              {:else}
                Load {COMMIT_HISTORY_LIMIT} more
              {/if}
            </button>
          {/if}
        </div>
      {/if}
    </div>
  {/if}
</section>

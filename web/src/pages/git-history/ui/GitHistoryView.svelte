<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import {
    COMMIT_HISTORY_LIMIT,
    GitContextMenu,
    absolutePathWithin,
    canLoadMoreGitHistory,
    commitFilesEntry,
    createGitCommitFilesService,
    describeGitHistoryFooter,
    gitCommitFiles,
    gitCommitFilesService,
    gitCommitFilesView,
    gitPanel,
    gitRepositoryService,
    isCommitExpanded,
    isNotARepositoryError,
    isUnreadableGitPath,
    snapshotSourceControlCommitFileMenu,
    snapshotSourceControlCommitMenu,
    sourceControlContextMenuAnchor,
    type GitCommitFileEntry,
    type SourceControlContextMenuAction,
    type SourceControlMenuSnapshot
  } from '@/entities/git-repository';
  import { createAbortScope } from '@/shared/lib';
  import {
    workbenchNavigationStore,
    workbenchTargetKey,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    assignGitGraphLanes,
    gitGraphLaneWidth,
    gitGraphLaneX
  } from '../model/gitGraphLanes';
  import { buildGitCommitGraphRows } from '../model/gitGraphViewModel';
  import {
    EMPTY_GIT_HISTORY_FILTER,
    filterGitHistoryRows,
    gitHistoryAuthors,
    gitHistoryBranches,
    gitHistoryRepositoryOptions,
    gitHistoryUncommittedRow,
    isGitHistoryFilterActive
  } from '../model/gitHistoryFilters';
  import GitHistoryCommitFiles from './GitHistoryCommitFiles.svelte';
  import GitHistoryCommitRow from './GitHistoryCommitRow.svelte';
  import GitHistoryToolbar from './GitHistoryToolbar.svelte';

  interface Props {
    target?: WorkbenchTarget | null;
    rootAvailable?: boolean;
    historyPath?: string;
    showing?: boolean;
  }
  let {
    target = null,
    rootAvailable = true,
    historyPath = '',
    showing = true
  }: Props = $props();

  let requestedHistory = '';
  let wasShowing = false;
  let surfaceHeld = false;
  let contextMenu = $state.raw<SourceControlMenuSnapshot | null>(null);
  let worktrees = $state.raw<{ path: string; branch: string | null }[]>([]);
  let overrideTarget = $state<WorkbenchTarget | null>(null);

  const historyPanel = gitPanel;
  const historyService = gitRepositoryService;
  const historyCommitFiles = gitCommitFiles;
  const historyCommitFilesService = createGitCommitFilesService({ owner: 'large' });
  const worktreeScope = createAbortScope();
  const historyInteraction = $derived(gitCommitFilesView(historyCommitFiles, 'large'));
  const activeTarget = $derived(overrideTarget ?? target);

  function acquireHistorySurface(): void {
    if (surfaceHeld) return;
    surfaceHeld = true;
    void historyService.ensureHistorySurface();
  }

  function releaseHistorySurface(): void {
    if (!surfaceHeld) return;
    surfaceHeld = false;
    historyService.releaseHistorySurface();
  }

  function releaseAllResources(): void {
    requestedHistory = '';
    releaseHistorySurface();
    historyCommitFilesService.release();
    worktreeScope.next();
  }

  onDestroy(() => {
    releaseAllResources();
    worktreeScope.dispose();
  });

  $effect(() => {
    const baseKey = target ? workbenchTargetKey(target) : '';
    void baseKey;
    overrideTarget = null;
  });

  $effect(() => {
    const becameShowing = showing && !wasShowing;
    wasShowing = showing;
    if (!showing) {
      untrack(() => releaseAllResources());
      return;
    }
    const current = rootAvailable ? activeTarget : null;
    const targetKey = current ? workbenchTargetKey(current) : '';
    const targetPath = historyPath.trim();
    const requestKey = `${targetKey}\u0000${targetPath}`;
    untrack(() => {
      if (requestKey === requestedHistory) {
        if (current) acquireHistorySurface();
        if (becameShowing && historyPanel.diffOwner !== 'large') {
          void historyCommitFilesService.restoreSelection();
        }
        return;
      }
      requestedHistory = requestKey;
      if (!current) {
        releaseHistorySurface();
        historyCommitFilesService.release();
        worktreeScope.next();
        worktrees = [];
        return;
      }
      historyService.activate(current);
      historyCommitFilesService.activate(current);
      if (targetPath) void historyService.showFileHistory(current, targetPath);
      else if (historyPanel.historyPath !== '') void historyService.clearHistoryPath();
      acquireHistorySurface();
      void loadWorktrees(targetKey);
      if (becameShowing && historyPanel.diffOwner !== 'large') {
        void historyCommitFilesService.restoreSelection();
      }
    });
  });

  async function loadWorktrees(expectedKey: string): Promise<void> {
    const signal = worktreeScope.next();
    try {
      const list = await historyService.listWorktrees(signal);
      if (!signal.aborted && historyPanel.targetKey === expectedKey && list) worktrees = list;
    } catch {
      // Optional enrichment for the repository selector.
    }
  }

  const ROW_HEIGHT = 24;
  const LANE_SPACING = 12;
  const LANE_OFFSET = 10;
  const GRAPH_MIN_WIDTH = 52;
  const MAX_DRAWN_LANES = 8;

  let filter = $state({ ...EMPTY_GIT_HISTORY_FILTER });

  const commits = $derived(buildGitCommitGraphRows(historyPanel.history));
  const rows = $derived(filterGitHistoryRows(commits, filter));
  const layout = $derived(
    assignGitGraphLanes(
      rows.map((row) => ({ sha: row.sha, parentShas: row.parentHint.parentShas }))
    )
  );
  const authors = $derived(gitHistoryAuthors(commits));
  const branches = $derived(gitHistoryBranches(commits));
  const repositories = $derived(gitHistoryRepositoryOptions(historyPanel.root, worktrees));
  const uncommitted = $derived(gitHistoryUncommittedRow(historyPanel.status, filter));
  const repositoryLabel = $derived.by(() => {
    const chosen = repositories.find((option) => option.path === historyPanel.root);
    if (!chosen) return 'No repository';
    return chosen.branch ? `${chosen.label} (${chosen.branch})` : chosen.label;
  });
  const footer = $derived(describeGitHistoryFooter(historyPanel));
  const canLoadMore = $derived(canLoadMoreGitHistory(historyPanel));
  const filtering = $derived(isGitHistoryFilterActive(filter));
  const drawnLanes = $derived(Math.min(layout.laneCount, MAX_DRAWN_LANES));
  const graphWidth = $derived(
    Math.max(gitGraphLaneWidth(drawnLanes, LANE_SPACING, LANE_OFFSET), GRAPH_MIN_WIDTH)
  );

  function pickRepository(path: string): void {
    if (!rootAvailable || !path || path === historyPanel.root || !target) return;
    const baseRoot = target.kind === 'session' ? target.checkoutRoot : target.folder;
    if (baseRoot && path === baseRoot.replace(/\/+$/, '')) {
      overrideTarget = null;
      return;
    }
    if (target.projectId) {
      overrideTarget = {
        kind: 'folder-view',
        machine: target.machine,
        projectId: target.projectId,
        folder: path
      };
    }
  }

  async function toggleCommit(sha: string, isMerge: boolean): Promise<void> {
    if (!rootAvailable) return;
    historyCommitFilesService.activate(historyPanel.target);
    await historyCommitFilesService.toggleCommit(sha, isMerge);
  }

  async function pickFile(sha: string, file: GitCommitFileEntry): Promise<void> {
    if (!rootAvailable) return;
    gitCommitFilesService.activate(historyPanel.target);
    const read = gitCommitFilesService.selectCommitFile(sha, file);
    workbenchNavigationStore.openDiff({ target: historyPanel.target });
    await read;
  }

  function openCommitMenu(
    sha: string,
    isMerge: boolean,
    expanded: boolean,
    event: MouseEvent
  ): void {
    event.preventDefault();
    contextMenu = snapshotSourceControlCommitMenu({
      sha,
      isMerge,
      expanded,
      anchor: sourceControlContextMenuAnchor(event)
    });
  }

  function openCommitFileMenu(sha: string, file: GitCommitFileEntry, event: MouseEvent): void {
    event.preventDefault();
    contextMenu = snapshotSourceControlCommitFileMenu({
      sha,
      file,
      readable: !isUnreadableGitPath(file.relativePath),
      anchor: sourceControlContextMenuAnchor(event)
    });
  }

  async function copyText(value: string): Promise<void> {
    if (typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(value);
    } catch {
      // Clipboard permission denied or unavailable.
    }
  }

  async function runContextAction(action: SourceControlContextMenuAction): Promise<void> {
    const menu = contextMenu;
    contextMenu = null;
    if (!menu || menu.kind === 'file') return;

    if (menu.kind === 'commit') {
      if (action === 'toggle-commit') await toggleCommit(menu.target.sha, menu.target.isMerge);
      else if (action === 'copy-hash') await copyText(menu.target.sha);
      return;
    }

    if (action === 'open-commit-diff') await pickFile(menu.target.sha, menu.target.file);
    else if (action === 'open-current-file' && historyPanel.target) {
      workbenchNavigationStore.openFile({
        target: historyPanel.target,
        path: menu.target.file.relativePath
      });
    } else if (action === 'copy-commit-path') {
      await copyText(
        historyPanel.root
          ? absolutePathWithin(historyPanel.root, menu.target.file.relativePath)
          : menu.target.file.relativePath
      );
    }
  }

  async function loadOlderHistory(): Promise<void> {
    if (!rootAvailable || !canLoadMore) return;
    await historyService.loadMoreHistory();
  }
</script>

<section class="git-history">
  {#if !rootAvailable}
    <p class="notice">Checkout/Worktree deleted.</p>
  {:else}
    <GitHistoryToolbar
      currentRoot={historyPanel.root ?? ''}
      {repositoryLabel}
      {repositories}
      historyPath={historyPanel.historyPath}
      bind:filter
      {branches}
      {authors}
      {filtering}
      shownCount={rows.length}
      totalCount={commits.length}
      {footer}
      activated={historyPanel.activated}
      loading={historyPanel.historyLoading}
      onPickRepository={pickRepository}
      onClearHistoryPath={() => void historyService.clearHistoryPath()}
      onRefresh={() => void historyService.refreshHistory()}
    />

    <ScrollArea type="always" class="min-h-0 flex-1 overflow-hidden">
      <div class="row head-row" style="--graph-width: {graphWidth}px">
        <span>Graph</span>
        <span>Message</span>
        <span class="right">Date</span>
        <span>Author</span>
        <span>Hash</span>
      </div>

      {#if historyPanel.desktopOnly}
        <p class="notice">Source control runs in the desktop app only. Nothing is loaded here.</p>
      {:else if historyPanel.historyError && commits.length === 0}
        <p class:bad={!isNotARepositoryError(historyPanel.historyError)} class="notice">
          {isNotARepositoryError(historyPanel.historyError)
            ? "This folder's Git history is unavailable."
            : historyPanel.historyError}
        </p>
      {:else if historyPanel.historyLoading && commits.length === 0}
        <p class="notice"><WorkingSpinner size={12} /> Reading the commit history…</p>
      {:else if commits.length === 0}
        <p class="notice">No commits yet. The first commit you make will appear here.</p>
      {:else}
        {#if uncommitted}
          <button
            type="button"
            class="row commit-row uncommitted"
            style="--graph-width: {graphWidth}px"
            title="{uncommitted.detail} — open Source Control"
            onclick={() => workbenchNavigationStore.selectRightTab('source-control')}
          >
            <svg class="graph" width={graphWidth} height={ROW_HEIGHT} aria-hidden="true">
              <circle
                cx={gitGraphLaneX(0, LANE_SPACING, LANE_OFFSET)}
                cy={ROW_HEIGHT / 2}
                r="3.5"
                fill="var(--color-bg)"
                stroke="var(--color-text-3)"
                stroke-width="1.5"
                stroke-dasharray="2 2"
              />
            </svg>
            <span class="message">
              <span class="subject uncommitted-subject">Uncommitted Changes</span>
              <Chip tone="count">{uncommitted.countLabel}</Chip>
            </span>
            <span class="date right">Now</span>
            <span class="author">{uncommitted.detail}</span>
            <span class="hash">*</span>
          </button>
        {/if}

        {#each rows as commit, index (commit.sha)}
          {@const lane = layout.rows[index]}
          {@const expanded = isCommitExpanded(historyCommitFiles, commit.sha, 'large')}
          {@const entry = commitFilesEntry(historyCommitFiles, commit.sha)}
          <GitHistoryCommitRow
            {commit}
            {lane}
            {drawnLanes}
            {graphWidth}
            {expanded}
            onToggle={(sha, isMerge) => void toggleCommit(sha, isMerge)}
            onContextMenu={openCommitMenu}
          />

          {#if expanded}
            <GitHistoryCommitFiles
              sha={commit.sha}
              isMerge={lane?.isMerge ?? false}
              {entry}
              {graphWidth}
              selectedCommitSha={historyInteraction.selectedCommitSha}
              selectedRelativePath={historyInteraction.selectedRelativePath}
              onPickFile={(sha, file) => void pickFile(sha, file)}
              onOpenMenu={openCommitFileMenu}
            />
          {/if}
        {/each}

        <div class="history-footer">
          <p class="notice quiet">
            {#if rows.length === 0}
              No commit in the history that is loaded matches the current filters.
            {:else if filter.branch && !filter.author && !filter.search.trim()}
              Showing {rows.length} commits from {filter.branch} among {commits.length} loaded.
            {:else if filtering}
              {rows.length} of {commits.length} loaded commits match the current filters.
            {:else if historyPanel.historyLoadingMore}
              <WorkingSpinner size={12} /> Reading older commits…
            {:else}
              {footer}
            {/if}
          </p>
          <Button
            variant="ghost"
            size="sm"
            disabled={!canLoadMore}
            onclick={() => void loadOlderHistory()}
          >
            {#if historyPanel.historyLoadingMore}
              <WorkingSpinner size={12} /> Reading older commits…
            {:else}
              {canLoadMore ? `Load ${COMMIT_HISTORY_LIMIT} older commits` : 'All commits loaded'}
            {/if}
          </Button>
        </div>
      {/if}
    </ScrollArea>

    {#if contextMenu}
      <GitContextMenu
        anchor={contextMenu.anchor}
        items={contextMenu.items}
        onSelect={(action) => void runContextAction(action)}
        onClose={() => (contextMenu = null)}
      />
    {/if}
  {/if}
</section>

<style>
  .git-history {
    display: flex;
    flex-direction: column;
    min-height: 0;
    height: 100%;
    overflow: hidden;
    background: var(--color-bg);
    color: var(--color-text);
  }

  .row {
    display: grid;
    grid-template-columns: var(--graph-width, 40px) minmax(0, 1fr) 156px 140px 78px;
    align-items: center;
    column-gap: 10px;
    width: 100%;
    padding: 0 10px 0 0;
    text-align: left;
  }

  .head-row {
    position: sticky;
    top: 0;
    z-index: 1;
    height: 24px;
    border-bottom: 1px solid var(--color-border);
    background: var(--color-surface);
    font-size: 12px;
    line-height: 16px;
    font-weight: 600;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--color-text-3);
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
  }

  .uncommitted-subject {
    font-style: italic;
    color: var(--color-text-2);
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

  .hash {
    font-family: var(--font-mono, ui-monospace, monospace);
    color: var(--color-text-3);
  }

  .history-footer {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 10px 12px;
  }

  .history-footer .notice {
    min-width: 0;
    padding: 0;
  }

  .notice {
    padding: 12px 10px;
    font-size: 12px;
    line-height: 16px;
    color: var(--color-text-2);
  }

  .notice.quiet {
    color: var(--color-text-3);
  }

  .notice.bad {
    color: var(--color-bad);
  }
</style>

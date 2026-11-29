<script lang="ts">
  /**
   * GitDiffView.svelte — the Changes tab.
   *
   * Shows every uncommitted change in the session's working copy — or, in
   * the Branch scope, everything since the branch left the default branch —
   * file under file, with the changed-file tree beside it (`MultiFileDiff`).
   */
  import { onDestroy, untrack } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import {
    gitCommitFiles,
    gitCommitFilesView,
    gitPanel,
    gitRepositoryService,
    isDiffMode,
    type DiffMode,
    type GitDiffRecord,
    type GitWorkingStatus
  } from '@/entities/git-repository';
  import {
    workbenchNavigationStore,
    workbenchSignalsStore,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { buttonVariants } from '@/shared/ui/button';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { IconButton } from '@/shared/ui/icon-button';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { diffTextOf, parsedDiffOf, splitDiffByFile } from '../model/diffRows';
  import MultiFileDiff from './MultiFileDiff.svelte';

  interface Props {
    target?: WorkbenchTarget | null;
    rootAvailable?: boolean;
    mode?: DiffMode;
    onModeChange?: (mode: DiffMode) => void;
    onTotals?: (totals: { added: number; removed: number }) => void;
  }
  let {
    target = null,
    rootAvailable = true,
    mode = 'unified',
    onModeChange,
    onTotals
  }: Props = $props();

  const READS_AT_ONCE = 4;
  const MODES = [
    { value: 'unified', label: 'Unified' },
    { value: 'side-by-side', label: 'Side by side' }
  ];

  const commitSha = $derived(
    gitPanel.diffOwner
      ? gitCommitFilesView(gitCommitFiles, gitPanel.diffOwner).selectedCommitSha
      : ''
  );
  const singleMode = $derived(commitSha !== '');
  const single = $derived<GitDiffRecord | null>(commitSha ? gitPanel.selectedDiff : null);

  let scope = $state<'uncommitted' | 'branch'>('uncommitted');
  let scopeMenuOpen = $state(false);
  let branchBase = $state('');
  let branchError = $state('');
  let workingIsBranch = false;

  let working = $state.raw<GitDiffRecord[]>([]);
  let unreadable = $state.raw<string[]>([]);
  let pending = $state(0);
  let reads = new AbortController();
  let view = $state<MultiFileDiff | null>(null);

  const files = $derived(singleMode ? (single ? [single] : []) : working);
  const totals = $derived(
    files.reduce(
      (sum, file) => {
        const parsed = parsedDiffOf(file);
        return {
          added: sum.added + parsed.addedCount,
          removed: sum.removed + parsed.removedCount
        };
      },
      { added: 0, removed: 0 }
    )
  );
  $effect(() => onTotals?.(totals));
  const singleLabel = $derived(`Commit ${commitSha.slice(0, 7)}`);

  function put(diff: GitDiffRecord): void {
    working = [...working.filter((file) => file.relativePath !== diff.relativePath), diff];
  }

  async function readAll(status: GitWorkingStatus, branch: boolean): Promise<void> {
    reads.abort();
    reads = new AbortController();
    const { signal } = reads;
    view?.reset();
    let paths = status.files.map((file) => file.relativePath);
    const wanted = new Set(paths);
    working =
      branch || workingIsBranch
        ? []
        : working.filter((file) => wanted.has(file.relativePath));
    workingIsBranch = branch;
    branchError = '';
    if (branch) {
      pending = 1;
      try {
        const answer = await gitRepositoryService.readBranchDiff(signal);
        if (signal.aborted) return;
        if (answer) {
          branchBase = answer.base;
          working = splitDiffByFile(answer.diff);
        } else {
          branchError = 'Comparing with the default branch needs an active repository.';
        }
      } catch (error) {
        if (signal.aborted) return;
        branchError = error instanceof Error ? error.message : String(error);
      }
      paths = status.files
        .filter((file) => file.status === 'untracked')
        .map((file) => file.relativePath);
    }
    unreadable = [];
    const queue = paths;
    const first = queue.indexOf(gitPanel.selectedPath);
    if (first > 0) queue.unshift(...queue.splice(first, 1));
    pending = queue.length;

    const worker = async (): Promise<void> => {
      for (let path = queue.shift(); path !== undefined; path = queue.shift()) {
        try {
          const diff = await gitRepositoryService.readWorkingDiff(path, signal);
          if (signal.aborted) return;
          if (diff) {
            put({
              ...diff,
              diff: diffTextOf(diff),
              originalContent: null,
              modifiedContent: null
            });
          } else {
            unreadable = [...unreadable, path];
          }
        } catch {
          if (signal.aborted) return;
          unreadable = [...unreadable, path];
        } finally {
          if (!signal.aborted) pending -= 1;
        }
      }
    };
    await Promise.all(Array.from({ length: READS_AT_ONCE }, worker));
  }

  async function loadFullText(path: string): Promise<void> {
    const { signal } = reads;
    try {
      const text = await gitRepositoryService.readWorkingFileText(path, signal);
      const shown = working.find((file) => file.relativePath === path);
      if (text !== null && shown && !signal.aborted) {
        put({ ...shown, modifiedContent: text });
      }
    } catch {
      // Keep collapsed gaps collapsed; the diff itself remains valid.
    }
  }

  onDestroy(() => reads.abort());

  $effect(() => {
    if (!target) return;
    untrack(() => {
      gitRepositoryService.activate(target);
    });
  });

  $effect(() => {
    if (singleMode || !rootAvailable) return;
    const activated = gitPanel.activated;
    const status = gitPanel.status;
    const branch = scope === 'branch';
    const _signalRev = workbenchSignalsStore.gitWorkingCopyRevision;
    void _signalRev;
    untrack(() => {
      if (!activated) {
        if (target) gitRepositoryService.activate(target);
      } else if (!status) {
        if (!gitPanel.statusLoading && !gitPanel.statusError && !gitPanel.desktopOnly) {
          void gitRepositoryService.refreshStatus();
        }
      } else {
        void readAll(status, branch);
      }
    });
  });

  function openAt(relativePath: string, line: number | null): void {
    const activeTarget = target ?? gitPanel.target;
    if (!rootAvailable || !activeTarget) return;
    workbenchNavigationStore.openFile({
      target: activeTarget,
      path: relativePath,
      line: line && line > 0 ? line : undefined
    });
  }
</script>

{#if scopeMenuOpen}
  <DropdownMenu.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        scopeMenuOpen = false;
      }}
    ></div>
  </DropdownMenu.Portal>
{/if}

<div class="diff-view">
  <header class="bar">
    {#if singleMode}
      <span class="scope">{singleLabel}</span>
    {:else}
      <DropdownMenu.Root bind:open={scopeMenuOpen}>
        <DropdownMenu.Trigger
          class={buttonVariants({ variant: 'ghost', size: 'sm' })}
          aria-label="Which changes to show"
        >
          {scope === 'branch'
            ? branchBase && !branchError
              ? `Branch vs ${branchBase}`
              : 'Branch'
            : 'Uncommitted'}
          <ChevronDown aria-hidden="true" />
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="start">
          <DropdownMenu.RadioGroup
            value={scope}
            onValueChange={(value) => {
              if (value === 'uncommitted' || value === 'branch') scope = value;
            }}
          >
            <DropdownMenu.RadioItem value="uncommitted">Uncommitted</DropdownMenu.RadioItem>
            <DropdownMenu.RadioItem value="branch">Branch</DropdownMenu.RadioItem>
          </DropdownMenu.RadioGroup>
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    {/if}
    <span class="counts"><em>+{totals.added}</em> <del>-{totals.removed}</del></span>
    {#if !singleMode && pending > 0}
      <span class="quiet">
        <WorkingSpinner size={12} /> Reading {pending} more {pending === 1 ? 'file' : 'files'}…
      </span>
    {/if}
    <span class="spacer"></span>
    <SegmentedControl
      size="sm"
      items={MODES}
      value={mode}
      aria-label="Diff layout"
      onValueChange={(value) => {
        if (isDiffMode(value)) onModeChange?.(value);
      }}
    />
    {#if !singleMode}
      <IconButton
        label="Refresh changes"
        size="xs"
        disabled={gitPanel.statusLoading}
        onclick={() => void gitRepositoryService.refreshStatus()}
      >
        <RefreshCw size={14} />
      </IconButton>
    {/if}
  </header>

  {#if !rootAvailable}
    <p class="notice">Checkout/Worktree deleted.</p>
  {:else if singleMode && gitPanel.diffLoading}
    <p class="notice"><WorkingSpinner size={12} /> Reading the changes…</p>
  {:else if singleMode && gitPanel.diffError}
    <p class="notice error">{gitPanel.diffError}</p>
  {:else if !singleMode && gitPanel.statusError}
    <p class="notice error">{gitPanel.statusError}</p>
  {:else if !singleMode && gitPanel.desktopOnly}
    <p class="notice">Reading the working copy needs the desktop app.</p>
  {:else if !singleMode && !gitPanel.activated && !target}
    <p class="notice">Pick a session with a project folder to see its changes.</p>
  {:else if !singleMode && !gitPanel.status}
    <p class="notice"><WorkingSpinner size={12} /> Reading the working copy…</p>
  {:else if !singleMode && files.length === 0 && pending > 0}
    <p class="notice"><WorkingSpinner size={12} /> Reading the changes…</p>
  {:else}
    {#if !singleMode && scope === 'branch' && branchError}
      <p class="notice error">{branchError}</p>
    {/if}
    {#if unreadable.length > 0}
      <p class="notice">Not shown here: {unreadable.join(', ')}</p>
    {/if}
    <MultiFileDiff
      bind:this={view}
      {files}
      {mode}
      focusPath={singleMode || pending > 0 ? '' : gitPanel.selectedPath}
      onOpenLine={openAt}
      onLoadFullText={singleMode ? undefined : (path) => void loadFullText(path)}
    />
  {/if}
</div>

<style>
  .diff-view {
    display: flex;
    flex-direction: column;
    height: 100%;
    width: 100%;
    min-height: 0;
    background: var(--color-bg);
    color: var(--color-text-2);
    font-size: 13px;
  }

  .bar {
    display: flex;
    flex: 0 0 auto;
    align-items: center;
    gap: 12px;
    min-height: 44px;
    padding: 6px 8px 6px 12px;
    border-bottom: 1px solid var(--color-border);
  }

  .scope {
    color: var(--color-text);
    white-space: nowrap;
  }

  .counts {
    font: 12px var(--font-mono);
    white-space: nowrap;
  }

  .counts em {
    color: var(--color-good);
    font-style: normal;
  }

  .counts del {
    color: var(--color-bad);
    text-decoration: none;
  }

  .quiet {
    color: var(--color-text-3);
    white-space: nowrap;
  }

  .spacer {
    flex: 1 1 auto;
  }

  .notice {
    margin: 0;
    padding: 10px 12px;
    color: var(--color-text-3);
  }

  .notice.error {
    color: var(--color-bad);
  }
</style>

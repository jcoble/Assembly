<script lang="ts">
  /**
   * SourceControlPanel.svelte — the Source control tab of the right column.
   * Implements Jesse's recorded Git panel decisions:
   * - Removed: 3rd checkout picker dropdown, "Viewing (read-only)" line, "Use as session checkout" button + hint.
   * - Kept: BranchMenu, commit box + Amend + Stage All + Commit + Draft message, Staged/Changes/Untracked
   *   sections (with conflicts shown as `U` in both Staged and Changes), CommitTimeline, and Git history below commits.
   */
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import GitBranch from '@lucide/svelte/icons/git-branch';
  import History from '@lucide/svelte/icons/history';
  import Sparkles from '@lucide/svelte/icons/sparkles';
  import { untrack } from 'svelte';
  import {
    describeGitBranchTitle,
    gitCommitFiles as defaultCommitFilesState,
    gitCommitFilesService as defaultCommitFilesService,
    gitCommitFilesView,
    gitRepositoryService as defaultService,
    hasStagedChanges,
    isGitFileUntracked,
    isNotARepositoryError,
    isPlainFolderError,
    type GitCommitFilesService,
    type GitCommitFilesState,
    type GitRepositoryService,
    type GitWorkingFile
  } from '@/entities/git-repository';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    canRequestDiscard,
    describeDiscardQuestion,
    reconcilePendingDiscard,
    type DiscardQuestion,
    type DiscardTarget
  } from '../model/discardConfirm';
  import {
    discardAllUntrackedCount,
    sourceControlDiffstat,
    sourceControlSections
  } from '../model/sourceControlSections';
  import AddRemoteDialog from './AddRemoteDialog.svelte';
  import BranchMenu from './BranchMenu.svelte';
  import ChangedFileRow from './ChangedFileRow.svelte';
  import CommitTimeline from './CommitTimeline.svelte';
  import DiscardConfirmDialog from './DiscardConfirmDialog.svelte';
  import SourceControlHeaderActions from './SourceControlHeaderActions.svelte';

  const READ_ONLY_REASON = 'This repository is currently read-only.';

  interface Props {
    visible?: boolean;
    target: WorkbenchTarget | null;
    rootAvailable?: boolean;
    service?: GitRepositoryService;
    commitFiles?: GitCommitFilesService;
    commitFilesState?: GitCommitFilesState;
    canWrite?: boolean;
    readOnlyReason?: string | null;
  }
  let {
    visible = true,
    target,
    rootAvailable = true,
    service = defaultService,
    commitFiles = defaultCommitFilesService,
    commitFilesState = defaultCommitFilesState,
    canWrite = true,
    readOnlyReason = null
  }: Props = $props();

  const panel = $derived(service.state);
  const commitInteraction = $derived(gitCommitFilesView(commitFilesState, 'compact'));
  const folder = $derived(
    panel.root ?? (target?.kind === 'folder-view' ? target.folder : (target?.checkoutRoot ?? ''))
  );
  const isRemote = $derived(Boolean(target && target.machine && target.machine !== 'local'));

  let historyKey = '';
  let wasVisible = false;

  function releaseHistorySurface(): void {
    if (historyKey === '') return;
    historyKey = '';
    service.releaseHistorySurface();
  }

  $effect(() => {
    const becameVisible = visible && !wasVisible;
    wasVisible = visible;
    if (!visible) untrack(() => (pendingDiscard = reconcilePendingDiscard(pendingDiscard, visible)));
    const activeTarget = rootAvailable ? target : null;
    if (!visible || !activeTarget) {
      untrack(() => releaseHistorySurface());
      return;
    }
    untrack(() => {
      service.activate(activeTarget);
      commitFiles.activate(activeTarget);
      const nextKey = service.state.targetKey;
      if (historyKey !== nextKey) {
        releaseHistorySurface();
        historyKey = nextKey;
        void service.ensureHistorySurface();
      }
      if (
        !service.state.status &&
        !service.state.statusLoading &&
        service.state.statusError === '' &&
        !service.state.desktopOnly
      ) {
        void service.refreshStatus();
      }
      if (becameVisible && panel.diffOwner !== 'compact') {
        if (commitInteraction.selectedCommitSha) void commitFiles.restoreSelection();
        else if (panel.selectedPaths.compact) {
          void service.showStoredDiff(activeTarget, panel.selectedPaths.compact, 'compact');
        }
      }
    });
  });

  $effect(() => () => releaseHistorySurface());

  const notARepository = $derived(
    isNotARepositoryError(panel.statusError) || isNotARepositoryError(panel.historyError)
  );

  const sections = $derived(sourceControlSections(panel.status));
  const diffstat = $derived(sourceControlDiffstat(panel.status));
  const staged = $derived(hasStagedChanges(panel.status));
  const busy = $derived(panel.actionBusy !== '');
  const cancellableBusy = $derived(
    panel.actionBusy === 'fetch' ||
      panel.actionBusy === 'pull' ||
      panel.actionBusy === 'push' ||
      panel.actionBusy === 'publish' ||
      panel.actionBusy === 'draft'
  );
  const files = $derived(panel.status?.files ?? []);

  const canChange = $derived(rootAvailable && canWrite && !readOnlyReason);
  const cannotChangeReason = $derived(
    !rootAvailable ? 'Checkout/Worktree deleted.' : (readOnlyReason ?? READ_ONLY_REASON)
  );
  const canInitRepository = $derived(canChange && isPlainFolderError(panel.statusError));

  let sectionOverrides = $state<Record<string, boolean>>({});
  let lastTargetKey = '';
  $effect(() => {
    if (panel.targetKey === lastTargetKey) return;
    lastTargetKey = panel.targetKey;
    sectionOverrides = {};
  });

  function isSectionOpen(id: string, fileCount: number): boolean {
    if (id in sectionOverrides) return Boolean(sectionOverrides[id]);
    return fileCount > 0 && files.length <= 200;
  }

  function toggleSection(id: string, fileCount: number): void {
    sectionOverrides = { ...sectionOverrides, [id]: !isSectionOpen(id, fileCount) };
  }

  let addRemoteOpen = $state(false);
  let addRemoteTargetKey = '';
  const canAddRemote = $derived(canChange && !busy);

  function openAddRemote(): void {
    if (!canAddRemote) return;
    addRemoteTargetKey = panel.targetKey;
    addRemoteOpen = true;
  }

  async function addRemote(name: string, url: string): Promise<string | null> {
    if (panel.targetKey !== addRemoteTargetKey) {
      return 'The repository changed. Close this dialog and add the remote again.';
    }
    if (busy) return 'Wait for the current source-control action to finish.';
    if (await service.addRemote(addRemoteTargetKey, name, url)) return null;
    return panel.actionError || 'The remote was not added. Refresh Source Control and try again.';
  }

  const stageablePaths = $derived(
    files
      .filter((file) => file.worktreeStatus !== '' || file.badge === '?')
      .map((file) => file.relativePath)
  );
  const canStageAll = $derived(canChange && !busy && stageablePaths.length > 0);
  const canCommit = $derived(canChange && !busy && staged && panel.commitMessage.trim() !== '');
  const canAmend = $derived(canChange && !busy);
  const canDiscardAll = $derived(canChange && !busy && files.length > 0);
  const canDraftMessage = $derived(canChange && !busy && files.length > 0);

  const stillRunning = 'Wait for the current source-control action to finish.';
  const refreshReason = $derived(
    !rootAvailable
      ? cannotChangeReason
      : panel.statusLoading || panel.historyLoading
        ? 'Source control is already refreshing.'
        : null
  );
  const discardAllReason = $derived(
    canDiscardAll
      ? null
      : !canChange
        ? cannotChangeReason
        : busy
          ? stillRunning
          : 'There are no changes to discard.'
  );
  const addRemoteReason = $derived(
    canAddRemote ? null : canChange ? stillRunning : cannotChangeReason
  );

  const stageHint = $derived.by(() => {
    if (!canChange) return cannotChangeReason;
    if (busy) return stillRunning;
    if (stageablePaths.length === 0) {
      return diffstat.filesChanged > files.length
        ? 'Only the files listed can be staged here; commit, stash or ignore files to see the rest.'
        : 'Everything is already staged.';
    }
    return `Stage ${stageablePaths.length === 1 ? 'the one changed file' : `all ${stageablePaths.length} changed files`}`;
  });

  const commitHint = $derived.by(() => {
    if (!canChange) return cannotChangeReason;
    if (busy) return stillRunning;
    if (panel.amend) {
      if (panel.commitMessage.trim() === '') {
        return 'Rewrite the last commit and keep its message. Do not amend a commit that is already pushed.';
      }
      return 'Rewrite the last commit. Do not amend a commit that is already pushed and shared.';
    }
    if (!staged) return 'Stage something first — a commit takes what is staged.';
    if (panel.commitMessage.trim() === '') return 'Type a commit message first.';
    return 'Commit the staged files';
  });

  function stageAll(): void {
    if (!canStageAll) return;
    if (diffstat.filesChanged <= files.length) void service.stageAll();
    else void service.stagePaths(stageablePaths);
  }

  function commit(): void {
    if (panel.amend) {
      if (!canAmend) return;
      void service.amendCommit();
      return;
    }
    if (!canCommit) return;
    void service.commit();
  }

  function commitOnShortcut(event: KeyboardEvent): void {
    if (event.key !== 'Enter' || !(event.metaKey || event.ctrlKey)) return;
    event.preventDefault();
    commit();
  }

  function stageOne(file: GitWorkingFile): void {
    if (!canChange || busy) return;
    void service.stagePaths([file.relativePath]);
  }

  function unstageOne(file: GitWorkingFile): void {
    if (!canChange || busy) return;
    void service.unstagePaths([file.relativePath]);
  }

  function initRepository(): void {
    if (!canInitRepository || busy) return;
    void service.initRepository();
  }

  let pendingDiscard = $state<{ question: DiscardQuestion; run: () => void } | null>(null);

  function askToDiscard(file: GitWorkingFile): void {
    if (!canRequestDiscard({ visible, canChange, busy })) return;
    const discardTarget: DiscardTarget = {
      relativePath: file.relativePath,
      untracked: isGitFileUntracked(file)
    };
    pendingDiscard = {
      question: describeDiscardQuestion({ scope: 'file', targets: [discardTarget] }),
      run: () => void service.discardPaths([discardTarget.relativePath])
    };
  }

  function askToDiscardAll(): void {
    if (!visible || !canDiscardAll) return;
    const untrackedCount = discardAllUntrackedCount(panel.status);
    pendingDiscard = {
      question: describeDiscardQuestion({ scope: 'all', targets: [], untrackedCount }),
      run: () => void service.discardAll(untrackedCount > 0)
    };
  }

  function confirmDiscard(): void {
    const pending = pendingDiscard;
    pendingDiscard = null;
    if (!visible || !pending || !canChange) return;
    pending.run();
  }

  function openGitHistory(): void {
    workbenchNavigationStore.openSecondaryTab('git-history', 'History', {
      target: panel.target ?? target
    });
  }
</script>

<div class="flex h-full min-h-0 w-full flex-col text-foreground" aria-label="Source control">
  <PanelHeader title="Source control" count={diffstat.filesChanged} data-testid="source-control-header">
    {#snippet actions()}
      <SourceControlHeaderActions
        {panel}
        {service}
        {folder}
        {canChange}
        {cannotChangeReason}
        {busy}
        {refreshReason}
        {discardAllReason}
        {addRemoteReason}
        onDiscardAll={askToDiscardAll}
        onOpenAddRemote={openAddRemote}
      />
    {/snippet}

    <span class="min-w-0" title={describeGitBranchTitle(panel.status)}>
      <BranchMenu {panel} {service} canWrite={canChange} readOnlyReason={cannotChangeReason} />
    </span>
  </PanelHeader>

  {#if !panel.activated && rootAvailable}
    <EmptyState
      title="No project selected yet"
      body="Pick a session and this panel shows that folder's source control."
    >
      {#snippet icon()}<GitBranch />{/snippet}
    </EmptyState>
  {:else if panel.desktopOnly}
    <EmptyState
      title="Source control runs in the desktop app"
      body="Nothing is loaded here. Open this project in the desktop app to see its changes."
    >
      {#snippet icon()}<GitBranch />{/snippet}
    </EmptyState>
  {:else if notARepository}
    {#snippet initRepositoryAction()}
      <div class="flex flex-col items-center gap-2">
        <Button size="sm" disabled={busy} onclick={initRepository}>
          {panel.actionBusy === 'init' ? 'Initializing…' : 'Initialize repository'}
        </Button>
        {#if panel.actionError !== ''}
          <p class="max-w-[42ch] text-sm text-[var(--color-bad)]">{panel.actionError}</p>
        {/if}
      </div>
    {/snippet}
    <EmptyState
      title="This folder is not a git work tree"
      body="It is a plain folder or a bare repository, so there are no changes to show."
      actions={canInitRepository ? initRepositoryAction : undefined}
    >
      {#snippet icon()}<GitBranch />{/snippet}
    </EmptyState>
  {:else if visible}
    <ScrollArea class="min-h-0 flex-1">
      <div class="flex flex-col gap-2 p-2">
        {#if !rootAvailable}
          <p class="text-sm text-muted-foreground" data-testid="source-control-checkout-deleted">
            Checkout/Worktree deleted.
          </p>
        {/if}

        <label class="flex flex-col gap-1">
          <span class="sr-only">Commit message</span>
          <textarea
            bind:value={panel.commitMessage}
            rows="3"
            data-testid="source-control-commit-message"
            placeholder="Message. Press Command-Enter to commit."
            disabled={!canChange}
            onkeydown={commitOnShortcut}
            class="dark:bg-input/30 border-input focus-visible:border-(color:--focus-border)
                   w-full min-w-0 resize-y rounded-lg border bg-transparent px-2.5 py-1.5 text-[13px]
                   leading-snug outline-none transition-colors placeholder:text-muted-foreground
                   disabled:pointer-events-none disabled:opacity-50"
          ></textarea>
        </label>

        <div class="flex items-center justify-between gap-2">
          <label
            class="flex shrink-0 items-center gap-1.5 text-sm text-muted-foreground"
            title="Rewrite the last commit instead of adding one. Never do this to a commit that is already pushed and shared."
          >
            <Switch
              size="sm"
              disabled={!canChange}
              checked={panel.amend}
              onCheckedChange={(on) => service.setAmend(on)}
              data-testid="source-control-amend-toggle"
            />
            Amend
          </label>
          <Button
            variant="ghost"
            size="xs"
            class="gap-1 px-1.5 text-xs text-muted-foreground"
            disabled={!canDraftMessage}
            title={canDraftMessage ? 'Draft a commit message from the current changes' : 'Make changes first to draft a commit message'}
            data-testid="source-control-draft-message"
            onclick={() => service.draftCommitMessage()}
          >
            {#if panel.actionBusy === 'draft'}
              <WorkingSpinner size={12} />
            {:else}
              <Sparkles class="size-3" aria-hidden="true" />
            {/if}
            Draft
          </Button>
        </div>

        <div class="flex items-center gap-2">
          <Button
            variant="secondary"
            size="sm"
            class="flex-1 rounded-full"
            disabled={!canStageAll}
            title={stageHint}
            data-testid="source-control-stage-all"
            onclick={stageAll}
          >
            Stage All
          </Button>
          <Button
            variant={(panel.amend ? canAmend : canCommit) ? 'default' : 'secondary'}
            size="sm"
            class="flex-1 rounded-full"
            disabled={panel.amend ? !canAmend : !canCommit}
            title={commitHint}
            data-testid="source-control-commit"
            onclick={commit}
          >
            {panel.amend ? 'Amend' : 'Commit'}
          </Button>
        </div>

        {#if panel.actionError !== ''}
          <p class="text-sm text-[var(--color-bad)]" role="alert">{panel.actionError}</p>
        {:else if panel.actionStatus !== ''}
          <div class="flex items-center gap-2 text-sm text-muted-foreground">
            <span class="min-w-0 flex-1">{panel.actionStatus}</span>
            {#if cancellableBusy}
              <Button variant="ghost" size="xs" onclick={() => service.cancelOperation()}>
                Cancel
              </Button>
            {/if}
          </div>
        {/if}

        {#if panel.statusError !== ''}
          <p class="text-sm text-[var(--color-bad)]">{panel.statusError}</p>
        {/if}

        {#if diffstat.filesChanged > files.length}
          <p class="text-sm text-muted-foreground" data-testid="source-control-capped">
            Showing {files.length.toLocaleString()} of {diffstat.filesChanged.toLocaleString()} changed files.
            Commit, stash or ignore files to see the rest.
          </p>
        {/if}

        {#each sections as section (section.id)}
          {@const open = isSectionOpen(section.id, section.files.length)}
          <section class="flex min-w-0 flex-col">
            <button
              type="button"
              class="flex min-h-6 items-center gap-1 rounded-md px-2 text-left text-sm
                     font-medium tracking-wide text-muted-foreground uppercase outline-none
                     transition-colors hover:text-foreground focus-visible:ring-3
                     focus-visible:ring-ring/50"
              aria-expanded={open}
              data-testid={`source-control-section-${section.id}`}
              onclick={() => toggleSection(section.id, section.files.length)}
            >
              <ChevronRight
                class={`chevron size-3.5 ${open ? 'is-open' : ''}`}
                aria-hidden="true"
              />
              <span>{section.label}</span>
              <Chip tone="count">{section.files.length}</Chip>
            </button>

            {#if open}
              {#if section.files.length === 0}
                <p class="px-2 py-1 text-sm text-muted-foreground">
                  {section.id === 'staged'
                    ? 'Nothing is staged yet.'
                    : section.id === 'untracked'
                      ? 'No new files.'
                      : 'No changes to files git already knows about.'}
                </p>
              {:else}
                {#each section.files as file (section.id + ':' + file.relativePath)}
                  <ChangedFileRow
                    {file}
                    root={rootAvailable ? folder : ''}
                    selected={panel.selectedPaths.compact === file.relativePath}
                    canWrite={canChange}
                    canOpenInEditor={rootAvailable && !readOnlyReason}
                    readOnlyReason={cannotChangeReason}
                    {busy}
                    {isRemote}
                    onStage={stageOne}
                    onUnstage={unstageOne}
                    onRequestDiscard={askToDiscard}
                    onActionError={(message) => {
                      panel.actionError = message;
                    }}
                  />
                {/each}
              {/if}
            {/if}
          </section>
        {/each}

        <CommitTimeline {panel} {service} {commitFiles} {commitFilesState} />

        <!-- Per Jesse's decision: Git history sits directly below Commits. -->
        <div class="px-2 pb-2">
          <Button
            variant="ghost"
            size="sm"
            class="w-full justify-start gap-2 text-muted-foreground hover:text-foreground"
            data-testid="source-control-open-history"
            onclick={openGitHistory}
          >
            <History class="size-3.5 shrink-0" aria-hidden="true" />
            Git history
          </Button>
        </div>
      </div>
    </ScrollArea>
  {/if}
</div>

{#if visible && pendingDiscard}
  <DiscardConfirmDialog
    question={pendingDiscard.question}
    open={true}
    onOpenChange={(next) => {
      if (!next) pendingDiscard = null;
    }}
    onConfirm={confirmDiscard}
  />
{/if}

<AddRemoteDialog bind:open={addRemoteOpen} onAdd={addRemote} />

<style>
  section :global(.row) {
    content-visibility: auto;
    contain-intrinsic-size: auto 28px;
  }

  section :global(.chevron) {
    transition: transform 120ms ease-out;
  }
  section :global(.chevron.is-open) {
    transform: rotate(90deg);
  }
  @media (prefers-reduced-motion: reduce) {
    section :global(.chevron) {
      transition: none;
    }
  }
</style>

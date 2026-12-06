<script lang="ts">
  /**
   * SourceControlPanel.svelte — the Source Control tab of the right column.
   * Integrates Option A unified Worktree + Branch switching (`WorktreeBranchMenu`),
   * explicit `checkout_conflict` stash-and-switch recovery, and deleted active worktree
   * recovery backed by `projectDirectoryStore`.
   */
  import GitBranch from '@lucide/svelte/icons/git-branch';
  import History from '@lucide/svelte/icons/history';
  import { onDestroy, untrack } from 'svelte';
  import {
    describeGitBranchTitle,
    gitCommitFiles as defaultCommitFilesState,
    gitCommitFilesService as defaultCommitFilesService,
    gitCommitFilesView,
    gitRepositoryService as defaultService,
    isGitFileUntracked,
    isNotARepositoryError,
    isPlainFolderError,
    type GitCommitFilesService,
    type GitCommitFilesState,
    type GitRepositoryService,
    type GitWorkingFile
  } from '@/entities/git-repository';
  import { projectDirectoryStore } from '@/entities/project';
  import {
    folderBasename,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import {
    startWorktreeCheckoutSwitch,
    type WorktreeSwitchHandle
  } from '../api/sourceControlSocket';
  import {
    isCheckoutConflictError,
    isMissingCheckoutError,
    normalizeGitPath,
    type PendingBranchConflict
  } from '../model/branchPicker';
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
  import CommitTimeline from './CommitTimeline.svelte';
  import DiscardConfirmDialog from './DiscardConfirmDialog.svelte';
  import SourceControlCommitBox from './SourceControlCommitBox.svelte';
  import SourceControlFileSections from './SourceControlFileSections.svelte';
  import SourceControlHeaderActions from './SourceControlHeaderActions.svelte';
  import SourceControlRecoveryBar from './SourceControlRecoveryBar.svelte';
  import WorktreeBranchMenu from './WorktreeBranchMenu.svelte';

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
  const selectedSession = $derived(sessionSelectionStore.selected);
  const effectiveProjectId = $derived(target?.projectId ?? selectedSession?.projectId ?? null);
  const linkedProject = $derived(
    effectiveProjectId ? projectDirectoryStore.getById(effectiveProjectId) : null
  );
  const mainCheckoutPath = $derived(normalizeGitPath(linkedProject?.rootPath));
  const folder = $derived(
    panel.root ?? (target?.kind === 'folder-view' ? target.folder : (target?.checkoutRoot ?? ''))
  );
  const isRemote = $derived(Boolean(target && target.machine && target.machine !== 'local'));

  let historyKey = '';
  let wasVisible = false;
  let menuOpen = $state(false);
  let lastAttemptedBranchSwitch = $state<PendingBranchConflict | null>(null);
  let worktreeSwitchBusy = $state(false);
  let worktreeSwitchHandle: WorktreeSwitchHandle | null = null;

  function stopWorktreeSwitch(): void {
    worktreeSwitchHandle?.dispose();
    worktreeSwitchHandle = null;
    worktreeSwitchBusy = false;
  }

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

  onDestroy(() => {
    releaseHistorySurface();
    stopWorktreeSwitch();
  });

  const notARepository = $derived(
    isNotARepositoryError(panel.statusError) || isNotARepositoryError(panel.historyError)
  );
  const missingWorktree = $derived(
    !notARepository &&
      (!rootAvailable ||
        isMissingCheckoutError(panel.statusError) ||
        isMissingCheckoutError(panel.historyError) ||
        (!panel.activated &&
          Boolean(selectedSession) &&
          Boolean(mainCheckoutPath) &&
          !selectedSession?.checkoutRoot &&
          !selectedSession?.root))
  );
  const missingWorktreeName = $derived(
    folderBasename(
      folder || selectedSession?.checkoutRoot || selectedSession?.root,
      'checkout'
    )
  );
  const activeConflict = $derived(
    panel.actionBusy === '' &&
      lastAttemptedBranchSwitch !== null &&
      isCheckoutConflictError(panel.actionError)
      ? lastAttemptedBranchSwitch
      : null
  );

  const sections = $derived(sourceControlSections(panel.status));
  const diffstat = $derived(sourceControlDiffstat(panel.status));
  const busy = $derived(panel.actionBusy !== '' || worktreeSwitchBusy);
  const cancellableBusy = $derived(
    panel.actionBusy === 'fetch' ||
      panel.actionBusy === 'pull' ||
      panel.actionBusy === 'push' ||
      panel.actionBusy === 'publish' ||
      panel.actionBusy === 'draft'
  );
  const files = $derived(panel.status?.files ?? []);

  const canChange = $derived(rootAvailable && !missingWorktree && canWrite && !readOnlyReason);
  const cannotChangeReason = $derived(
    !rootAvailable || missingWorktree
      ? 'Worktree is missing from disk.'
      : (readOnlyReason ?? READ_ONLY_REASON)
  );
  const canInitRepository = $derived(canChange && isPlainFolderError(panel.statusError));

  let lastTargetKey = '';
  $effect(() => {
    if (panel.targetKey === lastTargetKey) return;
    lastTargetKey = panel.targetKey;
    lastAttemptedBranchSwitch = null;
    stopWorktreeSwitch();
  });

  let addRemoteOpen = $state(false);
  let addRemoteTargetKey = '';
  const canAddRemote = $derived(canChange && !busy);
  const canDiscardAll = $derived(canChange && !busy && files.length > 0);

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

  const stillRunning = 'Wait for the current source-control action to finish.';
  const refreshReason = $derived(
    !rootAvailable || missingWorktree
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

  function handleSwitchWorktree(worktreePath: string, allowFolderFallback = false): void {
    const cleanPath = normalizeGitPath(worktreePath);
    if (!cleanPath || busy) return;
    lastAttemptedBranchSwitch = null;
    stopWorktreeSwitch();

    const switchTarget: WorkbenchTarget | null =
      target ??
      (effectiveProjectId
        ? {
            kind: 'folder-view',
            machine: linkedProject?.machine || selectedSession?.machine || 'local',
            projectId: effectiveProjectId,
            folder: cleanPath
          }
        : null);
    if (!switchTarget) return;

    worktreeSwitchBusy = true;
    panel.actionError = '';
    panel.actionStatus = `Switching to ${folderBasename(cleanPath)}…`;

    worktreeSwitchHandle = startWorktreeCheckoutSwitch({
      target: switchTarget,
      worktreePath: cleanPath,
      callbacks: {
        onSuccess(message) {
          worktreeSwitchHandle = null;
          worktreeSwitchBusy = false;
          panel.actionError = '';
          panel.actionStatus = message;
          void service.refresh();
        },
        onError(message, code) {
          worktreeSwitchHandle = null;
          worktreeSwitchBusy = false;
          if (
            (allowFolderFallback || missingWorktree) &&
            effectiveProjectId &&
            (code === 'folder_unavailable' || code === 'unsupported_resume' || code === 'busy')
          ) {
            sessionInspectedTargetStore.setFolderOverride({
              kind: 'folder-view',
              machine: switchTarget.machine,
              projectId: effectiveProjectId,
              folder: cleanPath
            });
            panel.actionError = '';
            panel.actionStatus = `Opened ${folderBasename(cleanPath)} in the right panel.`;
            return;
          }
          panel.actionStatus = '';
          panel.actionError = message;
        }
      }
    });
  }

  async function handleStashAndSwitch(): Promise<void> {
    const attempt = activeConflict;
    if (!attempt || busy) return;
    const stashed = await service.stashChanges(true, `Before switching to ${attempt.branch}`);
    if (!stashed) return;
    lastAttemptedBranchSwitch = attempt;
    if (attempt.kind === 'create') {
      await service.createBranch(attempt.branch, true);
    } else {
      await service.switchBranch(attempt.branch);
    }
  }

  function handleCancelConflict(): void {
    lastAttemptedBranchSwitch = null;
    panel.actionError = '';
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

    <div class="w-full min-w-0" title={describeGitBranchTitle(panel.status)}>
      <WorktreeBranchMenu
        {panel}
        {service}
        {target}
        canWrite={canChange}
        readOnlyReason={cannotChangeReason}
        {missingWorktree}
        {missingWorktreeName}
        fallbackProjectId={effectiveProjectId}
        fallbackRoot={mainCheckoutPath || null}
        bind:open={menuOpen}
        pendingConflict={activeConflict}
        onBranchSwitchStart={(attempt) => {
          lastAttemptedBranchSwitch = attempt;
        }}
        onStashAndSwitch={() => void handleStashAndSwitch()}
        onCancelConflict={handleCancelConflict}
        onSwitchWorktree={(wtPath) => handleSwitchWorktree(wtPath, missingWorktree)}
        onWorktreeCreated={(wtPath) => handleSwitchWorktree(wtPath, true)}
      />
    </div>
  </PanelHeader>

  {#if missingWorktree}
    <div class="flex flex-col gap-2 p-2.5">
      <SourceControlRecoveryBar
        missingWorktree={true}
        {missingWorktreeName}
        projectTitle={linkedProject?.title ?? 'project'}
        canSwitchToMain={Boolean(mainCheckoutPath)}
        {busy}
        onSwitchToMain={() => mainCheckoutPath && handleSwitchWorktree(mainCheckoutPath, true)}
        onChooseWorktree={() => (menuOpen = true)}
      />
      {#if panel.actionError !== '' && !isMissingCheckoutError(panel.actionError)}
        <p class="m-0 text-sm text-[var(--color-bad)]" role="alert">{panel.actionError}</p>
      {/if}
    </div>
  {:else if !panel.activated && rootAvailable}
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
        {#if activeConflict}
          <SourceControlRecoveryBar
            conflict={activeConflict}
            {busy}
            onStashAndSwitch={() => void handleStashAndSwitch()}
            onCancelConflict={handleCancelConflict}
          />
        {/if}

        <SourceControlCommitBox
          {panel}
          {service}
          {files}
          totalChanged={diffstat.filesChanged}
          {canChange}
          {cannotChangeReason}
          {busy}
          {cancellableBusy}
          suppressActionError={activeConflict !== null}
        />

        {#if panel.statusError !== ''}
          <p class="text-sm text-[var(--color-bad)]">{panel.statusError}</p>
        {/if}

        {#if diffstat.filesChanged > files.length}
          <p class="text-sm text-muted-foreground" data-testid="source-control-capped">
            Showing {files.length.toLocaleString()} of {diffstat.filesChanged.toLocaleString()} changed files.
            Commit, stash or ignore files to see the rest.
          </p>
        {/if}

        <SourceControlFileSections
          {sections}
          totalFiles={files.length}
          root={rootAvailable ? folder : ''}
          selectedPath={panel.selectedPaths.compact}
          canWrite={canChange}
          canOpenInEditor={rootAvailable && !readOnlyReason}
          readOnlyReason={cannotChangeReason}
          {busy}
          {isRemote}
          targetKey={panel.targetKey}
          onStage={stageOne}
          onUnstage={unstageOne}
          onRequestDiscard={askToDiscard}
          onActionError={(message) => {
            panel.actionError = message;
          }}
        />

        <CommitTimeline {panel} {service} {commitFiles} {commitFilesState} />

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

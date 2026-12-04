<script lang="ts">
  /**
   * Source Control Option A unified Worktree + Branch Switcher (`WorktreeBranchMenu.svelte`).
   * Uses `<Popover.Content class="z-[250] ..." data-occludes-chat="">` so nested filter/create
   * inputs have valid ARIA semantics and render cleanly above `.dismiss-backdrop` (`z-[249]`)
   * and native GPUI cutout slots.
   */
  import ArrowUpRight from '@lucide/svelte/icons/arrow-up-right';
  import Check from '@lucide/svelte/icons/check';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import GitBranch from '@lucide/svelte/icons/git-branch';
  import Search from '@lucide/svelte/icons/search';
  import { onDestroy } from 'svelte';

  import type {
    GitBranchItem,
    GitPanelState,
    GitRepositoryService,
    GitStashItem
  } from '@/entities/git-repository';
  import { cn, createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import * as Popover from '@/shared/ui/popover';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    createSourceControlWorktree,
    fetchSourceControlWorktrees
  } from '../api/sourceControlSocket';
  import {
    branchNameProblem,
    canCreateBranch,
    describeCurrentBranch,
    filterBranches,
    filterWorktrees,
    normalizeGitPath,
    worktreeDisplayName,
    worktreePillForBranch,
    type PendingBranchConflict,
    type SourceControlWorktreeItem
  } from '../model/branchPicker';
  import WorktreeBranchFooter from './WorktreeBranchFooter.svelte';

  interface Props {
    panel: GitPanelState;
    service: GitRepositoryService;
    target: WorkbenchTarget | null;
    canWrite: boolean;
    readOnlyReason: string;
    missingWorktree?: boolean;
    missingWorktreeName?: string;
    fallbackProjectId?: string | null;
    fallbackRoot?: string | null;
    open?: boolean;
    pendingConflict?: PendingBranchConflict | null;
    onBranchSwitchStart?: (attempt: PendingBranchConflict) => void;
    onStashAndSwitch?: () => void;
    onCancelConflict?: () => void;
    onSwitchWorktree?: (worktreePath: string) => void;
    onWorktreeCreated?: (worktreePath: string, message: string) => void;
  }

  let {
    panel,
    service,
    target,
    canWrite,
    readOnlyReason,
    missingWorktree = false,
    missingWorktreeName = '',
    fallbackProjectId = null,
    fallbackRoot = null,
    open = $bindable(false),
    pendingConflict = null,
    onBranchSwitchStart,
    onStashAndSwitch,
    onCancelConflict,
    onSwitchWorktree,
    onWorktreeCreated
  }: Props = $props();

  let worktrees = $state<SourceControlWorktreeItem[]>([]);
  let branches = $state<GitBranchItem[]>([]);
  let stashes = $state<GitStashItem[]>([]);
  let listError = $state('');
  let createError = $state('');
  let loading = $state(false);
  let creatingWorktree = $state(false);
  let query = $state('');
  let newBranch = $state('');
  let loadSeq = 0;

  const readScope = createAbortScope();
  const createScope = createAbortScope();

  onDestroy(() => {
    readScope.dispose();
    createScope.dispose();
  });

  const busy = $derived(panel.actionBusy !== '' || creatingWorktree);
  const current = $derived(
    missingWorktree ? 'missing on disk' : describeCurrentBranch(panel.status?.branch)
  );
  const ahead = $derived(panel.status?.ahead ?? 0);
  const behind = $derived(panel.status?.behind ?? 0);
  const activeRoot = $derived(
    normalizeGitPath(
      panel.status?.checkoutRoot ??
        panel.root ??
        (target?.kind === 'folder-view' ? target.folder : target?.checkoutRoot)
    )
  );
  const activeWorktree = $derived(
    worktrees.find((wt) => normalizeGitPath(wt.path) === activeRoot) ?? null
  );
  const triggerWorktreeChip = $derived.by(() => {
    if (missingWorktree && missingWorktreeName) return missingWorktreeName;
    if (activeWorktree && !activeWorktree.isMain) return activeWorktree.folderName;
    if (
      activeRoot &&
      fallbackRoot &&
      normalizeGitPath(activeRoot) !== normalizeGitPath(fallbackRoot)
    ) {
      return worktreeDisplayName(activeRoot, false);
    }
    return '';
  });

  const filteredWorktrees = $derived(filterWorktrees(worktrees, query));
  const filteredBranches = $derived(filterBranches(branches, query));
  const existingNames = $derived(branches.map((branch) => branch.name));
  const nameProblem = $derived(branchNameProblem(newBranch, existingNames));
  const canCreate = $derived(
    canCreateBranch(newBranch, existingNames, { canWrite, busy })
  );
  const hasChanges = $derived((panel.status?.files ?? []).length > 0);
  const triggerDisabled = $derived(!panel.activated && !missingWorktree);

  async function loadCatalog(): Promise<void> {
    if (!panel.activated && !missingWorktree) return;
    const seq = ++loadSeq;
    const signal = readScope.next();
    loading = true;
    listError = '';
    try {
      if (panel.activated && !missingWorktree) {
        const [wtSettled, branchSettled, stashSettled] = await Promise.allSettled([
          fetchSourceControlWorktrees(target, fallbackProjectId, signal),
          service.listBranches(signal),
          service.listStashes(signal)
        ]);
        if (seq !== loadSeq || signal.aborted) return;

        const wtRows = wtSettled.status === 'fulfilled' ? wtSettled.value : [];
        const branchList = branchSettled.status === 'fulfilled' ? branchSettled.value : null;
        const stashList = stashSettled.status === 'fulfilled' ? stashSettled.value : null;

        worktrees = wtRows;
        branches = branchList?.branches ?? [];
        stashes = stashList ?? [];

        const firstRejection =
          wtSettled.status === 'rejected'
            ? wtSettled.reason
            : branchSettled.status === 'rejected'
              ? branchSettled.reason
              : stashSettled.status === 'rejected'
                ? stashSettled.reason
                : null;
        const allFailed =
          wtSettled.status === 'rejected' &&
          branchSettled.status === 'rejected' &&
          stashSettled.status === 'rejected';
        if (firstRejection !== null && (allFailed || (wtRows.length === 0 && branches.length === 0))) {
          listError =
            firstRejection instanceof Error ? firstRejection.message : String(firstRejection);
        }
      } else {
        const wtRows = await fetchSourceControlWorktrees(target, fallbackProjectId, signal);
        if (seq !== loadSeq || signal.aborted) return;
        worktrees = wtRows;
        branches = [];
        stashes = [];
      }
    } catch (error) {
      if (seq !== loadSeq || signal.aborted) return;
      listError = error instanceof Error ? error.message : String(error);
    } finally {
      if (seq === loadSeq) loading = false;
    }
  }

  function handleOpenChange(next: boolean): void {
    open = next;
    if (next) {
      query = '';
      newBranch = '';
      createError = '';
      loading = worktrees.length === 0 && branches.length === 0;
      void loadCatalog();
    } else {
      readScope.next();
    }
  }

  function pickWorktree(wtPath: string): void {
    if (normalizeGitPath(wtPath) === activeRoot && !missingWorktree) {
      open = false;
      return;
    }
    open = false;
    onSwitchWorktree?.(wtPath);
  }

  async function pickBranch(branch: GitBranchItem): Promise<void> {
    const pill = worktreePillForBranch(branch, worktrees, activeRoot);
    if (pill) {
      pickWorktree(pill.path);
      return;
    }
    if (!canWrite || busy || branch.isCurrent) return;
    open = false;
    onBranchSwitchStart?.({ kind: 'switch', branch: branch.name });
    await service.switchBranch(branch.name);
  }

  async function createAndSwitchBranch(): Promise<void> {
    if (!canCreate) return;
    const name = newBranch.trim();
    newBranch = '';
    createError = '';
    open = false;
    onBranchSwitchStart?.({ kind: 'create', branch: name });
    await service.createBranch(name, true);
  }

  async function createNewWorktree(): Promise<void> {
    if (!canCreate) return;
    const name = newBranch.trim();
    const signal = createScope.next();
    creatingWorktree = true;
    createError = '';
    try {
      const res = await createSourceControlWorktree(
        {
          target,
          projectId: target?.projectId ?? fallbackProjectId,
          root: activeRoot || fallbackRoot,
          branch: name,
          createBranch: true
        },
        signal
      );
      if (signal.aborted) return;
      newBranch = '';
      open = false;
      const createdPath = normalizeGitPath(res.worktree?.path);
      if (createdPath) {
        onWorktreeCreated?.(createdPath, res.message || `Created worktree for ${name}.`);
      }
    } catch (error) {
      if (signal.aborted) return;
      createError = error instanceof Error ? error.message : String(error);
    } finally {
      creatingWorktree = false;
    }
  }

  async function stashAll(): Promise<void> {
    if (!canWrite || busy || !hasChanges) return;
    open = false;
    await service.stashChanges(true, '');
  }

  async function popLatestStash(sha: string | null): Promise<void> {
    if (!canWrite || busy) return;
    open = false;
    await service.popStash(sha);
  }

  function openWorktreesTab(): void {
    open = false;
    workbenchNavigationStore.selectRightTab('worktrees');
  }

  const SECTION_HEADING =
    'px-2.5 pt-2 pb-1 text-[10.5px] font-semibold uppercase tracking-[0.07em] text-[var(--color-text-3)]';
</script>

<svelte:window
  onkeydown={(event) => {
    if (open && event.key === 'Escape') {
      event.stopPropagation();
      handleOpenChange(false);
    }
  }}
/>

<Popover.Root bind:open onOpenChange={handleOpenChange}>
  {#if open}
    <Popover.Portal>
      <div
        class="dismiss-backdrop z-[249]"
        aria-hidden="true"
        onpointerdown={(event) => {
          event.stopPropagation();
          handleOpenChange(false);
        }}
      ></div>
    </Popover.Portal>
  {/if}

  <Popover.Trigger
    class={cn(
      'flex h-7 w-full min-w-0 items-center gap-1.5 rounded-md border border-border/70',
      'bg-secondary/45 px-2 text-left text-[12.5px] text-foreground transition-colors',
      'hover:bg-secondary/80 disabled:pointer-events-none disabled:opacity-50',
      'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50'
    )}
    disabled={triggerDisabled}
    title={missingWorktree
      ? 'Active worktree is missing on disk. Click to choose another checkout.'
      : `Checked-out branch: ${current}`}
    data-testid="worktree-branch-menu-trigger"
  >
    <GitBranch class="size-3.5 shrink-0 text-[var(--color-accent)]" aria-hidden="true" />
    {#if triggerWorktreeChip}
      <span
        class="max-w-[96px] shrink-0 truncate rounded bg-secondary px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground"
        data-testid="worktree-branch-trigger-chip"
      >
        {triggerWorktreeChip}
      </span>
    {/if}
    <span class="min-w-0 flex-1 truncate font-medium">{current}</span>
    {#if behind > 0}
      <span
        class="shrink-0 text-[11.5px] text-[var(--color-attention)]"
        aria-label={`${behind} commit${behind === 1 ? '' : 's'} behind`}
      >
        ↓{behind}
      </span>
    {/if}
    {#if ahead > 0}
      <span
        class="shrink-0 text-[11.5px] text-[var(--color-live)]"
        aria-label={`${ahead} commit${ahead === 1 ? '' : 's'} ahead`}
      >
        ↑{ahead}
      </span>
    {/if}
    <ChevronDown class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
  </Popover.Trigger>

  <Popover.Content
    align="start"
    class="next-shell z-[250] w-[304px] max-w-[92vw] animate-none! gap-0 p-0"
    data-occludes-chat=""
    data-testid="worktree-branch-menu"
  >
    {#if pendingConflict}
      <div
        class="flex flex-col gap-1.5 border-b border-border/70 bg-[color-mix(in_srgb,var(--color-attention)_12%,transparent)] px-2.5 py-2"
        data-testid="worktree-branch-menu-conflict"
      >
        <p class="m-0 text-[11.5px] leading-snug text-foreground">
          Uncommitted changes block switching to <strong>{pendingConflict.branch}</strong>.
        </p>
        <div class="flex items-center gap-1.5">
          <Button
            size="xs"
            variant="default"
            class="h-6 px-2 text-[11.5px]"
            disabled={busy}
            onclick={() => {
              open = false;
              onStashAndSwitch?.();
            }}
          >
            Stash changes & switch
          </Button>
          <Button
            size="xs"
            variant="ghost"
            class="h-6 px-2 text-[11.5px]"
            disabled={busy}
            onclick={() => onCancelConflict?.()}
          >
            Cancel
          </Button>
        </div>
      </div>
    {/if}

    <div class="relative border-b border-border/70 p-2">
      <Search
        class="pointer-events-none absolute top-1/2 left-4 size-3.5 -translate-y-1/2 text-muted-foreground"
        aria-hidden="true"
      />
      <Input
        class="h-7 pl-7 text-[12.5px]"
        placeholder="Filter worktrees or branches…"
        autocomplete="off"
        spellcheck={false}
        bind:value={query}
        data-testid="worktree-branch-filter"
      />
    </div>

    <div class="max-h-[260px] overflow-y-auto pb-1">
      {#if loading}
        <p class="flex items-center gap-1.5 px-3 py-2 text-[12px] text-muted-foreground">
          <WorkingSpinner size={12} /> Reading worktrees and branches…
        </p>
      {:else if listError}
        <p class="px-3 py-2 text-[12px] text-[var(--color-bad)]" role="alert">{listError}</p>
      {:else}
        {#if filteredWorktrees.length > 0}
          <div class={SECTION_HEADING}>Checkouts / Worktrees</div>
          <div class="flex flex-col gap-0.5 px-1.5">
            {#each filteredWorktrees as wt (wt.path)}
              {@const isActive = !missingWorktree && normalizeGitPath(wt.path) === activeRoot}
              <button
                type="button"
                class={cn(
                  'flex w-full min-w-0 items-center justify-between gap-2 rounded-md px-2 py-1.5 text-left text-[12.5px] transition-colors',
                  isActive ? 'bg-secondary/90 text-foreground' : 'text-foreground hover:bg-secondary/60'
                )}
                disabled={busy}
                title={wt.path}
                data-testid={`worktree-option-${wt.folderName}`}
                onclick={() => pickWorktree(wt.path)}
              >
                <span class="min-w-0 flex-1 truncate">
                  <span class="font-medium">{worktreeDisplayName(wt.path, wt.isMain)}</span>
                  {#if wt.branch}
                    <span class="text-muted-foreground"> · {wt.branch}</span>
                  {/if}
                </span>
                <span class="flex shrink-0 items-center gap-1">
                  {#if isActive}
                    <span
                      class="rounded-full bg-[color-mix(in_srgb,var(--color-accent)_18%,transparent)] px-1.5 py-0.5 text-[10.5px] font-medium text-[var(--color-accent)]"
                    >
                      Active
                    </span>
                    <Check class="size-3.5 text-[var(--color-accent)]" aria-hidden="true" />
                  {:else if wt.isDirty}
                    <span class="text-[11px] font-medium text-[var(--color-attention)]">
                      • dirty
                    </span>
                  {:else if wt.isMain}
                    <span class="text-[11px] text-muted-foreground">Primary</span>
                  {/if}
                </span>
              </button>
            {/each}
          </div>
        {/if}

        {#if !missingWorktree}
          <div class={SECTION_HEADING}>Branches</div>
          <div class="flex flex-col gap-0.5 px-1.5">
            {#if filteredBranches.length === 0}
              <p class="px-2 py-1 text-[12px] text-muted-foreground">
                {branches.length === 0 ? 'No local branches found.' : 'No branch matches.'}
              </p>
            {:else}
              {#each filteredBranches as branch (branch.name)}
                {@const pill = worktreePillForBranch(branch, worktrees, activeRoot)}
                <button
                  type="button"
                  class={cn(
                    'flex w-full min-w-0 items-center justify-between gap-2 rounded-md px-2 py-1.5 text-left text-[12.5px] transition-colors',
                    branch.isCurrent
                      ? 'bg-secondary/90 font-medium text-foreground'
                      : 'text-foreground hover:bg-secondary/60 disabled:opacity-50'
                  )}
                  disabled={busy || (!pill && (!canWrite || branch.isCurrent))}
                  title={pill
                    ? `Checked out in ${pill.label} — click to jump there`
                    : canWrite
                      ? `Switch to ${branch.name}`
                      : readOnlyReason}
                  data-testid={`branch-option-${branch.name}`}
                  onclick={() => void pickBranch(branch)}
                >
                  <span class="min-w-0 flex-1 truncate">{branch.name}</span>
                  {#if branch.isCurrent}
                    <Check class="size-3.5 shrink-0 text-[var(--color-accent)]" aria-hidden="true" />
                  {:else if pill}
                    <span
                      class="inline-flex shrink-0 items-center gap-0.5 rounded bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_16%,transparent)] px-1.5 py-0.5 text-[10.5px] font-medium text-[var(--color-info,#60a5fa)]"
                      data-testid="branch-worktree-pill"
                    >
                      <ArrowUpRight class="size-3" aria-hidden="true" />
                      {pill.label}
                    </span>
                  {/if}
                </button>
              {/each}
            {/if}
          </div>
        {/if}
      {/if}
    </div>

    <WorktreeBranchFooter
      {missingWorktree}
      {canWrite}
      {readOnlyReason}
      {busy}
      {creatingWorktree}
      {hasChanges}
      {stashes}
      bind:newBranch
      {nameProblem}
      {createError}
      {canCreate}
      onCreateBranch={() => void createAndSwitchBranch()}
      onCreateWorktree={() => void createNewWorktree()}
      onStashAll={() => void stashAll()}
      onPopLatestStash={(sha) => void popLatestStash(sha)}
      onManageWorktrees={openWorktreesTab}
    />
  </Popover.Content>
</Popover.Root>

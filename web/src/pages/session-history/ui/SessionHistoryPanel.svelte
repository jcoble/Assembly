<script lang="ts">
  /**
   * SessionHistoryPanel.svelte — the History tab of the right column.
   *
   * Known sessions grouped by machine, project and checkout, most recent first,
   * powered by `.NET` `sessions/rail`, `sessions/page`, `engine/entity`, and
   * `engine/entities`.
   */
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import History from '@lucide/svelte/icons/history';
  import Laptop from '@lucide/svelte/icons/laptop';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Search from '@lucide/svelte/icons/search';
  import Server from '@lucide/svelte/icons/server';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';
  import { onMount, untrack } from 'svelte';

  import { backendClockStore } from '@/shared/lib';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import * as Collapsible from '@/shared/ui/collapsible';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    SESSION_HISTORY_SCOPE_OPTIONS,
    SessionHistoryPanelStore
  } from '../model/sessionHistoryStore.svelte';
  import {
    buildSessionHistoryViewModel,
    filterSessionHistoryRecords,
    isSessionHistoryGroupOpen,
    type SessionHistoryWorktreeGroup
  } from '../model/sessionHistoryViewModel';
  import {
    buildSessionLibrary,
    type SessionHistoryFilters
  } from '../model/sessionLibraryModel';
  import { sessionLibraryState } from '../model/sessionLibraryStore.svelte';
  import SessionHistoryCard from './SessionHistoryCard.svelte';

  interface Props {
    visible: boolean;
    root: string;
    ownedId: string | null;
    target: WorkbenchTarget | null;
  }

  let { visible, root, ownedId, target }: Props = $props();

  const store = new SessionHistoryPanelStore();
  let historyViewport = $state<HTMLElement | null>(null);

  const now = $derived(new Date(backendClockStore.nowMs));
  const query = $derived(sessionLibraryState.query);
  const summaryLibrary = $derived(buildSessionLibrary(store.ownedSessions, []));
  const activeRecord = $derived(
    summaryLibrary.find((record) => record.ownedId === ownedId) ?? null
  );
  const projectKey = $derived(activeRecord?.projectGroupKey ?? null);
  const historyFilters = $derived<SessionHistoryFilters>({
    query: sessionLibraryState.query,
    provider: sessionLibraryState.provider,
    model: sessionLibraryState.model,
    dateFrom: sessionLibraryState.dateFrom || null,
    dateTo: sessionLibraryState.dateTo || null,
    scope: sessionLibraryState.scope,
    workspacePath: root.trim() || null,
    projectKey,
    machine: activeRecord?.machine ?? 'local'
  });
  const historyFilterKey = $derived(
    [
      historyFilters.query,
      historyFilters.provider,
      historyFilters.model,
      historyFilters.dateFrom,
      historyFilters.dateTo,
      historyFilters.scope,
      historyFilters.workspacePath,
      historyFilters.projectKey,
      historyFilters.machine
    ].join('\0')
  );
  const summaryRecords = $derived(
    visible ? filterSessionHistoryRecords(summaryLibrary, historyFilters) : []
  );
  const summaryViewModel = $derived(
    buildSessionHistoryViewModel(summaryRecords, { query, windowState: store.windowState })
  );
  const loadedProjects = $derived(
    new Map(
      buildSessionHistoryViewModel(summaryRecords, {
        query,
        windowState: store.windowState,
        checkouts: store.checkouts
      }).projects.flatMap((project) => {
        const loadedKeys = new Set(store.loadedRecords.map((record) => record.key));
        const worktrees = project.worktrees.map((worktree) => {
          const rows =
            loadedKeys.size > 0
              ? worktree.rows.filter((row) => loadedKeys.has(row.record.key))
              : worktree.rows;
          return {
            ...worktree,
            rows,
            olderCount: worktree.olderCount + worktree.rows.length - rows.length
          };
        });
        const hasRows = worktrees.some((worktree) => worktree.rows.length > 0);
        if (!hasRows && !isSessionHistoryGroupOpen(store.collapseState, 'project', project.key)) {
          return [];
        }
        return [[project.key, { ...project, worktrees }] as const];
      })
    )
  );

  onMount(() => store.mount());

  $effect(() => {
    store.syncContext(visible, target);
  });

  $effect(() => {
    const isVisible = visible;
    if (!isVisible) return;
    return untrack(() => {
      const stopClock = backendClockStore.acquire();
      void store.triggerRescan();
      return () => {
        stopClock();
      };
    });
  });

  $effect(() => {
    if (visible) return;
    untrack(() => store.resetGroupState());
  });

  $effect(() => {
    void root;
    void ownedId;
    void historyFilterKey;
    untrack(() => store.resetGroupState());
  });

  $effect(() => {
    const viewport = historyViewport;
    if (!visible || !viewport) return;
    const onScroll = (): void => {
      if (viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight <= 120) {
        void store.loadOlderVisibleSessions(summaryRecords, summaryViewModel, loadedProjects);
      }
    };
    viewport.addEventListener('scroll', onScroll, { passive: true });
    return () => viewport.removeEventListener('scroll', onScroll);
  });
</script>

<div class="history-panel flex h-full min-h-0 flex-col">
  <PanelHeader title="History">
    {#snippet actions()}
      <IconButton
        label="Look for sessions again"
        disabled={store.scanning}
        onclick={() => void store.triggerRescan()}
      >
        <RefreshCw />
      </IconButton>
    {/snippet}
    <span data-testid="session-history-host-line" class="flex min-w-0 items-center gap-1.5 text-xs text-[var(--color-text-3)]">
      <span data-testid="session-history-host" class="shrink-0">
        {summaryViewModel.totalCount} {summaryViewModel.totalCount === 1 ? 'session' : 'sessions'}
      </span>
      {#if summaryViewModel.machines.length === 1}
        {@const machine = summaryViewModel.machines[0].key}
        <span aria-hidden="true">·</span>
        {#if machine === 'local'}
          <Laptop class="size-[13px] shrink-0" aria-hidden="true" />
        {:else}
          <Server class="size-[13px] shrink-0" aria-hidden="true" />
        {/if}
        <span class="truncate">{store.machineLabelFor(machine)}</span>
      {/if}
    </span>
  </PanelHeader>
  <div data-testid="session-history-scope" class="px-2 py-1">
    <SegmentedControl
      items={SESSION_HISTORY_SCOPE_OPTIONS}
      value={sessionLibraryState.scope}
      size="sm"
      class="grid w-full grid-cols-3"
      aria-label="Session history scope"
      onValueChange={(value) => store.setScope(value)}
    />
  </div>
  <div class="relative px-2 py-2">
    <Search class="pointer-events-none absolute top-1/2 left-6 size-[16px] -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
    <Input
      class="h-8 rounded-full border-transparent bg-muted dark:bg-muted pl-9 text-[13px]"
      placeholder="Search sessions"
      autocomplete="off"
      spellcheck="false"
      value={query}
      oninput={(event) => store.search(event.currentTarget.value)}
    />
  </div>

  {#if store.actionNotice}
    <div class="mx-2 mb-2 flex items-start justify-between gap-2 rounded-md border border-border bg-muted/60 px-2.5 py-1.5 text-xs text-muted-foreground">
      <span>{store.actionNotice}</span>
      <button
        type="button"
        class="shrink-0 text-foreground/70 hover:text-foreground"
        aria-label="Dismiss notice"
        onclick={() => (store.actionNotice = null)}
      >×</button>
    </div>
  {/if}

  {#snippet sessionRows(worktree: SessionHistoryWorktreeGroup)}
    {#each worktree.rows as row (row.record.key)}
      <SessionHistoryCard
        record={row.record}
        title={row.displayTitle}
        machineLabel={store.machineLabelFor(row.record.machine)}
        machineScanning={store.scanning}
        runningElsewhere={false}
        expanded={store.expandedKey === row.record.key}
        {now}
        onToggle={() => void store.toggleCard(row)}
        onAction={(id) => void store.runAction(row.record, id)}
        onCopyText={(value) => void store.copyText(value)}
        onOpenLog={(path) => workbenchNavigationStore.openFile({ target, path })}
        detail={store.detailsByKey[row.record.key]}
        detailsLoading={store.detailLoadingKey === row.record.key}
      />
    {/each}
    {#if worktree.olderCount > 0 && store.loadingOlder}
      <div class="flex justify-center px-3 py-1.5" aria-label="Loading older sessions">
        <WorkingSpinner size={12} />
      </div>
    {/if}
  {/snippet}

  {#if visible}
    <ScrollArea type="always" class="min-h-0 flex-1" bind:viewportRef={historyViewport}>
      {#if summaryViewModel.projects.length === 0}
        <EmptyState
          title={query ? 'Nothing matches that search' : 'No past sessions yet'}
          body={query
            ? 'Try a shorter search, or part of a project name.'
            : 'Sessions you have run appear here, grouped by project, with everything needed to pick one back up.'}
        >
          {#snippet icon()}<History />{/snippet}
        </EmptyState>
      {:else}
        {#each summaryViewModel.projects as project, projectIndex (project.key)}
          {#if summaryViewModel.showMachines && (projectIndex === 0 || summaryViewModel.projects[projectIndex - 1].machine !== project.machine)}
            {@const machineCount = summaryViewModel.machines
              .find((machine) => machine.key === project.machine)
              ?.projects.reduce((total, group) => total + group.count, 0)}
            <h2 class="sticky top-0 z-20 mt-1 flex h-7 items-center gap-1.5 bg-card px-3.5 text-[11px]
                       font-semibold tracking-[0.04em] text-[var(--color-text-3)] uppercase">
              {#if project.machine === 'local'}
                <Laptop class="size-[13px] shrink-0" aria-hidden="true" />
              {:else}
                <Server class="size-[13px] shrink-0" aria-hidden="true" />
              {/if}
              <span class="min-w-0 flex-1 truncate">{store.machineLabelFor(project.machine)}</span>
              <span class="text-xs font-normal tracking-normal tabular-nums">{machineCount}</span>
            </h2>
          {/if}
          {@const open = isSessionHistoryGroupOpen(store.collapseState, 'project', project.key)}
          {@const loadedProject = loadedProjects.get(project.key)}
          <Collapsible.Root {open} onOpenChange={() => void store.toggleProject(project)}>
            <h2 class={`sticky z-10 bg-card px-1.5 ${summaryViewModel.showMachines ? 'top-7' : 'top-0'}`}>
              <Collapsible.Trigger
                class="flex h-7 w-full items-center gap-1.5 rounded-[var(--radius-sm)] px-2 text-left
                       text-[13px] font-medium text-foreground outline-none transition-colors
                       hover:bg-[var(--color-hover)] focus-visible:shadow-(--focus-ring)"
              >
                {#if store.loadingProjectKey === project.key}
                  <WorkingSpinner size={14} />
                {:else}
                  <ChevronRight
                    class={`size-3.5 shrink-0 transition-transform duration-150 ${open ? 'rotate-90' : ''}`}
                    aria-hidden="true"
                  />
                {/if}
                <span class="min-w-0 flex-1 truncate">{project.name}</span>
                <span class="pl-2 text-xs font-normal text-[var(--color-text-3)] tabular-nums">{project.count}</span>
              </Collapsible.Trigger>
            </h2>

            <Collapsible.Content>
              {#if store.loadOutcome?.state === 'failed'}
                <div class="flex items-center justify-between gap-2 px-3 py-2 text-sm text-muted-foreground">
                  <span>Could not load sessions.</span>
                  <Button size="sm" variant="ghost" onclick={() => void store.toggleProject(project, true)}>
                    Retry
                  </Button>
                </div>
              {:else}
                {#if loadedProject}
                  <div>
                    {#each loadedProject.worktrees as worktree (worktree.key)}
                      {@const worktreeOpen =
                        loadedProject.singleCheckout ||
                        isSessionHistoryGroupOpen(store.collapseState, 'worktree', worktree.key)}
                      {#if loadedProject.singleCheckout}
                        {@render sessionRows(worktree)}
                      {:else}
                        <Collapsible.Root
                          open={worktreeOpen}
                          onOpenChange={() => store.toggleWorktree(worktree.key)}
                        >
                          {@const branch = worktree.rows
                            .map((row) => row.record.owned?.branch ?? row.record.available?.branchHint)
                            .find(Boolean)}
                          <Collapsible.Trigger
                            class="mx-1.5 flex h-[26px] w-[calc(100%-12px)] items-center gap-1.5 rounded-[var(--radius-sm)]
                                   pr-2 pl-[22px] text-left text-xs text-[var(--color-text-2)] outline-none
                                   transition-colors hover:bg-[var(--color-hover)] focus-visible:shadow-(--focus-ring)"
                            title={branch ? `${worktree.path} · branch ${branch}` : worktree.path}
                          >
                            <ChevronRight
                              class={`size-3 shrink-0 text-[var(--color-text-3)] transition-transform duration-150 ${worktreeOpen ? 'rotate-90' : ''}`}
                              aria-hidden="true"
                            />
                            <span class="min-w-0 truncate">{worktree.name}</span>
                            <span class="ml-auto pl-2 text-[var(--color-text-3)] tabular-nums">{worktree.count}</span>
                          </Collapsible.Trigger>
                          <Collapsible.Content style="--indent: 36px">
                            {@render sessionRows(worktree)}
                          </Collapsible.Content>
                        </Collapsible.Root>
                      {/if}
                    {/each}
                  </div>
                {/if}
                {#if store.loadOutcome?.state === 'incomplete'}
                  <div class="flex items-center justify-between gap-2 px-3 py-2 text-sm text-muted-foreground">
                    <span>{store.loadOutcome.missingKeys.length} sessions could not be loaded.</span>
                    <Button
                      size="sm"
                      variant="ghost"
                      onclick={async () => {
                        await store.triggerRescan();
                        await store.toggleProject(project, true);
                      }}
                    >
                      Retry
                    </Button>
                  </div>
                {/if}
              {/if}
            </Collapsible.Content>
          </Collapsible.Root>
        {/each}
      {/if}
    </ScrollArea>
  {/if}
</div>

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape' && store.pendingDelete !== null) {
      event.preventDefault();
      event.stopPropagation();
      store.pendingDelete = null;
    }
  }}
/>

<AlertDialog.Root
  open={store.pendingDelete !== null}
  onOpenChange={(open) => {
    if (!open) store.pendingDelete = null;
  }}
>
  <AlertDialog.Content
    portalProps={{ disabled: true }}
    interactOutsideBehavior="close"
    escapeKeydownBehavior="close"
    class="rounded-lg bg-background text-foreground ring-[var(--color-border)] shadow-[var(--shadow-lg)]"
    data-testid="session-history-delete-confirm"
  >
    <AlertDialog.Header>
      <AlertDialog.Title class="flex items-center gap-1.5 text-[14px] leading-snug font-semibold">
        <TriangleAlert class="size-4 shrink-0 text-[var(--color-bad)]" aria-hidden="true" />
        Delete this session?
      </AlertDialog.Title>
      <AlertDialog.Description class="text-[13px] leading-relaxed text-muted-foreground">
        “{store.pendingDelete?.title ?? ''}” is removed from this app. The transcript file on disk is
        left alone, and this cannot be undone from here.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer class="bg-transparent">
      <AlertDialog.Cancel size="sm" class="text-[13px]">Keep it</AlertDialog.Cancel>
      <AlertDialog.Action
        size="sm"
        variant="destructive"
        class="text-[13px]"
        onclick={() => void store.confirmDelete()}
      >
        Delete session
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<style>
  .history-panel :global([data-slot='scroll-area-thumb']) {
    background: color-mix(in srgb, var(--color-text) 24%, transparent);
  }
</style>

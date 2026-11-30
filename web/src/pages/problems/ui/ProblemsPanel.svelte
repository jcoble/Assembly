<script lang="ts">
  /**
   * Problems panel — diagnostics grouped by file, worst severity first, filterable,
   * clicking any row opens its file at that line via `workbenchNavigationStore.openFile`.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/components/problems/ProblemsPanel.svelte`.
   */
  import { onDestroy } from 'svelte';
  import type { Snippet } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import CircleX from '@lucide/svelte/icons/circle-x';
  import Info from '@lucide/svelte/icons/info';
  import Lightbulb from '@lucide/svelte/icons/lightbulb';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Search from '@lucide/svelte/icons/search';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';

  import { sessionInspectedTargetStore } from '@/entities/session';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Badge } from '@/shared/ui/badge';
  import * as Collapsible from '@/shared/ui/collapsible';
  import { Input } from '@/shared/ui/input';
  import { activateProblems, refreshProblems, resetProblemsActivation } from '../model/problemsService';
  import {
    countProblems,
    describeProblemCounts,
    describeProblemsEmptyState,
    describeProblemsSource,
    filterProblemRows,
    groupProblemsByFile,
    problemRowKey,
    problemsEmptyKind,
    problemsState,
    setProblemsFilter,
    severityWord,
    type ProblemRow,
    type ProblemSeverity
  } from '../model/problemsStore.svelte';

  interface Props {
    headerStart?: Snippet;
    headerEnd?: Snippet;
  }
  let { headerStart, headerEnd }: Props = $props();

  let closedFiles = $state<Record<string, boolean>>({});

  const visibleRows = $derived(filterProblemRows(problemsState.rows, problemsState.filter));
  const groups = $derived(groupProblemsByFile(visibleRows));
  const totals = $derived(countProblems(visibleRows));
  const emptyKind = $derived(
    problemsEmptyKind({
      activated: problemsState.activated,
      loading: problemsState.loading,
      root: problemsState.root,
      rows: problemsState.rows,
      filter: problemsState.filter,
      error: problemsState.error,
      unavailableReason: problemsState.unavailableReason,
      source: problemsState.source,
      filesConsidered: problemsState.filesConsidered
    })
  );
  const emptyState = $derived(
    emptyKind ? describeProblemsEmptyState(emptyKind, problemsState.unavailableReason) : null
  );
  const sourceLine = $derived(
    describeProblemsSource(problemsState.source, problemsState.filesConsidered)
  );

  const SEVERITY_ICONS = {
    error: CircleX,
    warning: TriangleAlert,
    info: Info,
    hint: Lightbulb
  } as const;

  const SEVERITY_TONE: Record<ProblemSeverity, string> = {
    error: 'text-[var(--color-bad)]',
    warning: 'text-[var(--color-attention)]',
    info: 'text-[var(--color-live)]',
    hint: 'text-[var(--color-text-2)]'
  };

  function folderPart(relativePath: string): string {
    const cut = relativePath.lastIndexOf('/');
    return cut === -1 ? '' : relativePath.slice(0, cut);
  }

  function isOpen(path: string): boolean {
    return closedFiles[path] !== true;
  }

  function setFileOpen(path: string, open: boolean): void {
    closedFiles = { ...closedFiles, [path]: !open };
  }

  function openProblem(row: ProblemRow): void {
    workbenchNavigationStore.openFile({
      target: sessionInspectedTargetStore.target,
      path: row.relativePath,
      line: row.line
    });
  }

  function inspectedWorkspace(): { root: string | null; machine: string | null } {
    const inspected = sessionInspectedTargetStore.target;
    if (!inspected) return { root: null, machine: null };
    const root = inspected.kind === 'folder-view' ? inspected.folder : inspected.checkoutRoot;
    return { root, machine: inspected.machine ?? null };
  }

  $effect(() => {
    const { root, machine } = inspectedWorkspace();
    activateProblems(root, machine);
  });

  onDestroy(() => {
    resetProblemsActivation();
  });

  function handleRefresh(): void {
    const { root, machine } = inspectedWorkspace();
    void refreshProblems(root ?? problemsState.root, machine);
  }
</script>

{#snippet severityCount(severity: ProblemSeverity, value: number)}
  {#if value > 0}
    {@const Icon = SEVERITY_ICONS[severity]}
    <Badge
      variant="secondary"
      title="{value} {severityWord(severity, value)}"
      class="h-5 gap-1 px-1.5 text-[12px] font-normal {SEVERITY_TONE[severity]}"
    >
      <Icon aria-hidden="true" />
      {value}
    </Badge>
  {/if}
{/snippet}

<div class="flex h-full min-h-0 flex-col text-[var(--color-text)]" data-testid="problems-panel">
  <div
    class="flex shrink-0 flex-wrap items-center gap-2 border-b border-[var(--color-border)] px-2 py-1.5"
  >
    {#if headerStart}
      {@render headerStart()}
    {:else}
      <h2 class="text-[13px] font-semibold">Problems</h2>
    {/if}
    <div class="flex items-center gap-1">
      {@render severityCount('error', totals.error)}
      {@render severityCount('warning', totals.warning)}
      {@render severityCount('info', totals.info)}
      {@render severityCount('hint', totals.hint)}
    </div>
    <span class="text-[12px] text-[var(--color-text-2)]">
      {describeProblemCounts(totals)}
    </span>

    <div class="relative ml-auto w-[220px] max-w-[45%]">
      <Search
        class="pointer-events-none absolute top-1/2 left-2 size-3.5 -translate-y-1/2 text-[var(--color-text-3)]"
        aria-hidden="true"
      />
      <Input
        type="search"
        placeholder="Filter problems"
        aria-label="Filter problems"
        value={problemsState.filter}
        oninput={(event) => setProblemsFilter(event.currentTarget.value)}
        class="h-7 rounded-md bg-[var(--color-elevated)] pl-7 text-[13px] md:text-[13px]"
      />
    </div>

    <button
      type="button"
      class="flex h-7 shrink-0 items-center gap-1.5 rounded-md bg-[var(--color-elevated)]
             px-2 text-[12px] text-[var(--color-text-2)] transition-colors
             hover:bg-[var(--color-hover)] hover:text-[var(--color-text)]
             focus-visible:ring-3 focus-visible:ring-ring/50 outline-none
             disabled:opacity-60"
      disabled={problemsState.loading}
      title="Ask the language server again"
      onclick={handleRefresh}
    >
      <RefreshCw class="size-3.5" aria-hidden="true" />
      {problemsState.loading ? 'Looking…' : 'Refresh'}
    </button>

    {#if headerEnd}{@render headerEnd()}{/if}
  </div>

  {#if sourceLine && problemsState.rows.length > 0}
    <p class="shrink-0 px-2 py-1 text-[12px] text-[var(--color-text-2)]">{sourceLine}</p>
  {/if}

  {#if problemsState.error}
    <p class="shrink-0 px-2 py-1 text-[13px] text-[var(--color-bad)]">{problemsState.error}</p>
  {/if}

  <div class="min-h-0 flex-1 overflow-y-auto px-1 pb-2">
    {#if emptyState}
      <div class="flex flex-col gap-1 px-2 py-4">
        <p class="text-[13px] text-[var(--color-text)]">{emptyState.headline}</p>
        <p class="text-[12px] text-[var(--color-text-2)]">{emptyState.hint}</p>
        {#if sourceLine && problemsState.rows.length === 0 && problemsState.source}
          <p class="text-[12px] text-[var(--color-text-3)]">{sourceLine}</p>
        {/if}
      </div>
    {:else}
      {#each groups as group (group.path)}
        <Collapsible.Root
          open={isOpen(group.path)}
          onOpenChange={(open) => setFileOpen(group.path, open)}
          class="border-b border-[var(--color-border)]"
        >
          <Collapsible.Trigger
            class="flex w-full min-w-0 items-center gap-1.5 rounded-md px-1 py-1 text-left
                   text-[var(--color-text-2)] transition-colors hover:bg-[var(--color-elevated)]
                   hover:text-[var(--color-text)] focus-visible:ring-3 focus-visible:ring-ring/50
                   outline-none"
            title={group.path}
          >
            {#if isOpen(group.path)}
              <ChevronDown class="size-3.5 shrink-0" aria-hidden="true" />
            {:else}
              <ChevronRight class="size-3.5 shrink-0" aria-hidden="true" />
            {/if}
            <span class="shrink-0 text-[13px] text-[var(--color-text)]">{group.fileName}</span>
            {#if folderPart(group.relativePath)}
              <span class="truncate text-[12px] text-[var(--color-text-3)]">
                {folderPart(group.relativePath)}
              </span>
            {/if}
            <span class="ml-auto flex shrink-0 items-center gap-1 pl-2">
              {@render severityCount('error', group.counts.error)}
              {@render severityCount('warning', group.counts.warning)}
              {@render severityCount('info', group.counts.info)}
              {@render severityCount('hint', group.counts.hint)}
            </span>
          </Collapsible.Trigger>

          <Collapsible.Content>
            <div class="flex flex-col pb-1">
              {#each group.rows as row (problemRowKey(row))}
                {@const Icon = SEVERITY_ICONS[row.severity]}
                <button
                  type="button"
                  class="problem-row flex w-full min-w-0 items-center gap-1.5 rounded-md py-0.5 pr-2
                         pl-6 text-left transition-colors hover:bg-[var(--color-elevated)]
                         focus-visible:ring-3 focus-visible:ring-ring/50 outline-none"
                  title="{severityWord(row.severity, 1)} · {row.message}"
                  onclick={() => openProblem(row)}
                >
                  <Icon
                    class="size-3.5 shrink-0 {SEVERITY_TONE[row.severity]}"
                    aria-hidden="true"
                  />
                  <span class="truncate text-[13px] text-[var(--color-text)]">{row.message}</span>
                  {#if row.source}
                    <span class="shrink-0 text-[12px] text-[var(--color-text-3)]">
                      {row.source}
                    </span>
                  {/if}
                  <span class="ml-auto shrink-0 pl-2 text-[12px] text-[var(--color-text-2)]">
                    {row.line}:{row.column}
                  </span>
                </button>
              {/each}
            </div>
          </Collapsible.Content>
        </Collapsible.Root>
      {/each}
    {/if}
  </div>
</div>

<style>
  .problem-row {
    content-visibility: auto;
    contain-intrinsic-size: auto 24px;
  }
</style>

<script lang="ts">
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import FileText from '@lucide/svelte/icons/file-text';
  import List from '@lucide/svelte/icons/list';
  import ListTodo from '@lucide/svelte/icons/list-todo';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Search from '@lucide/svelte/icons/search';
  import Settings2 from '@lucide/svelte/icons/settings-2';
  import { onMount, untrack } from 'svelte';

  import { cn } from '@/shared/lib';
  import type { NotionTaskOpenRequest } from '@/shared/routing';
  import { buttonVariants } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { FilterPills } from '@/shared/ui/filter-pills';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import * as Select from '@/shared/ui/select';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { openExternalNotionUrl } from '../model/notionOAuthModel';
  import { matchNotionProjectOption } from '../model/notionProjectMatch';
  import {
    splitTaskTitle,
    taskPriorityTone,
    taskStatusTone
  } from '../model/notionTasksModel';
  import { NotionTasksStore } from '../model/notionTasksStore.svelte';
  import NotionTaskSetupCard from './NotionTaskSetupCard.svelte';
  import NotionTaskViewer from './NotionTaskViewer.svelte';

  const TASK_ROW_HEIGHT = 64;
  const TASK_ROW_OVERSCAN = 5;

  interface Props {
    /** The active session's folder; the list follows the Notion project it maps to. */
    root?: string;
    /** Pending deep-link request from Chat (`TSK-XXXX` or Notion page URL). */
    openRequest?: NotionTaskOpenRequest | null;
    /** Fallback handler invoked when a Notion link is not a task or Notion is disconnected. */
    onOpenFallbackUrl?: (url: string) => void;
    /** Called after `openRequest` finishes handling so stale requests do not replay on remount. */
    onRequestHandled?: (seq: number) => void;
  }
  let {
    root = '',
    openRequest = null,
    onOpenFallbackUrl,
    onRequestHandled
  }: Props = $props();

  const store = new NotionTasksStore();
  let taskViewport = $state<HTMLElement | null>(null);
  let taskLoadSentinel = $state<HTMLElement | null>(null);
  let taskScrollTop = $state(0);
  let taskViewportHeight = $state(800);
  let optionsOpen = $state(false);
  let sortSelectOpen = $state(false);
  let directionSelectOpen = $state(false);
  let projectSelectOpen = $state(false);

  function closeTaskOptions(): void {
    sortSelectOpen = false;
    directionSelectOpen = false;
    projectSelectOpen = false;
    optionsOpen = false;
  }

  function onOptionsOpenChange(next: boolean): void {
    optionsOpen = next;
    if (!next) {
      sortSelectOpen = false;
      directionSelectOpen = false;
      projectSelectOpen = false;
    }
  }

  const firstTaskIndex = $derived(
    Math.max(0, Math.floor(taskScrollTop / TASK_ROW_HEIGHT) - TASK_ROW_OVERSCAN)
  );
  const lastTaskIndex = $derived(
    Math.min(
      store.tasks.length,
      Math.ceil((taskScrollTop + taskViewportHeight) / TASK_ROW_HEIGHT) + TASK_ROW_OVERSCAN
    )
  );
  const visibleTasks = $derived(store.tasks.slice(firstTaskIndex, lastTaskIndex));
  const matchedSessionProject = $derived(matchNotionProjectOption(root, store.projects));
  const sessionProjectId = $derived(matchedSessionProject?.id ?? '');
  const projectFilterLabel = $derived(
    store.projects.find((project) => project.id === store.projectFilter)?.title ?? ''
  );
  const filterGroups = $derived(
    [
      { id: 'status', label: 'Status', options: store.statuses.map((value) => ({ value, label: value })) },
      { id: 'priority', label: 'Priority', options: store.priorities.map((value) => ({ value, label: value })) }
    ].filter((group) => group.options.length > 0)
  );
  const filtered = $derived(
    Boolean(
      store.search ||
        store.projectFilter ||
        store.filters.status?.length ||
        store.filters.priority?.length
    )
  );

  function setFilters(next: Record<string, string[]>): void {
    store.filters = next;
    if (taskViewport) taskViewport.scrollTop = 0;
  }

  function applySearch(event: SubmitEvent): void {
    event.preventDefault();
    store.search = store.searchDraft.trim();
    void store.reloadCached();
  }

  function directionLabel(direction: string): string {
    if (store.sortBy === 'taskNumber') return direction === 'asc' ? 'Lowest first' : 'Highest first';
    return direction === 'asc' ? 'A to Z' : 'Z to A';
  }

  onMount(() => store.mount());

  $effect(() => {
    const req = openRequest;
    if (!req) return;
    untrack(() => {
      store.openTaskRequest(req, {
        onOpenFallbackUrl: (url) => onOpenFallbackUrl?.(url),
        onHandled: (seq) => onRequestHandled?.(seq)
      });
    });
  });

  $effect(() => {
    const next = sessionProjectId;
    untrack(() => store.followSessionProject(next));
  });

  $effect(() => {
    const viewport = taskViewport;
    if (!viewport) return;
    const onScroll = (): void => {
      taskScrollTop = viewport.scrollTop;
      taskViewportHeight = viewport.clientHeight;
    };
    onScroll();
    viewport.addEventListener('scroll', onScroll, { passive: true });
    const resize = new ResizeObserver(onScroll);
    resize.observe(viewport);
    return () => {
      viewport.removeEventListener('scroll', onScroll);
      resize.disconnect();
    };
  });

  $effect(() => {
    const scrollRoot = taskViewport;
    const target = taskLoadSentinel;
    if (!scrollRoot || !target || !store.hasMore) return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) void store.loadMore();
      },
      { root: scrollRoot, rootMargin: `${TASK_ROW_HEIGHT * 3}px 0px` }
    );
    observer.observe(target);
    return () => observer.disconnect();
  });
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key !== 'Escape') return;
    if (sortSelectOpen || directionSelectOpen || projectSelectOpen) {
      event.stopPropagation();
      sortSelectOpen = false;
      directionSelectOpen = false;
      projectSelectOpen = false;
    } else if (optionsOpen) {
      event.stopPropagation();
      optionsOpen = false;
    }
  }}
/>

{#if optionsOpen}
  <DropdownMenu.Portal>
    <div
      class="dismiss-backdrop"
      style="z-index: 249; pointer-events: auto;"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        closeTaskOptions();
      }}
    ></div>
  </DropdownMenu.Portal>
{/if}

<div class="relative h-full min-h-0 overflow-hidden">
  <section
    class="absolute inset-0 flex min-h-0 flex-col transition-transform duration-200 motion-reduce:transition-none {store.selectedTask ? '-translate-x-full' : 'translate-x-0'}"
    aria-hidden={store.selectedTask !== null}
    inert={store.selectedTask !== null}
  >
    <!-- The Codex file-pane header: a row of pill controls, then the search. -->
    <header class="flex flex-none flex-col gap-2 px-2 pt-1.5 pb-2" aria-label="Tasks">
      <div class="flex min-w-0 items-center gap-1">
        <DropdownMenu.Root open={optionsOpen} onOpenChange={onOptionsOpenChange}>
          <DropdownMenu.Trigger
            class={cn(
              buttonVariants({ variant: 'secondary', size: 'sm' }),
              'h-7 min-w-0 rounded-full px-3 text-[13px] [&_svg]:size-[16px]',
              store.projectFilter && 'text-[var(--color-accent)]'
            )}
            aria-label="View task options"
          >
            <List aria-hidden="true" />
            <span class="truncate">{projectFilterLabel || 'All projects'}</span>
            <ChevronDown aria-hidden="true" />
          </DropdownMenu.Trigger>
          <DropdownMenu.Content
            align="start"
            sideOffset={7}
            class="flex w-[296px]! flex-col gap-[var(--space-3)] p-[var(--space-4)] text-foreground"
          >
            <div class="flex min-h-8 items-center justify-between gap-3">
              <span class="text-[13px] text-foreground">Sort</span>
              <Select.Root
                type="single"
                bind:open={sortSelectOpen}
                value={store.sortBy}
                onValueChange={(value) => {
                  store.sortBy = value === 'title' ? 'title' : 'taskNumber';
                  void store.reloadCached();
                }}
              >
                <Select.Trigger size="sm" class="min-w-[132px]" aria-label="Sort tasks">
                  {store.sortBy === 'taskNumber' ? 'Task number' : 'Title'}
                </Select.Trigger>
                <Select.Content>
                  <Select.Item value="taskNumber" label="Task number" />
                  <Select.Item value="title" label="Title" />
                </Select.Content>
              </Select.Root>
            </div>
            <div class="flex min-h-8 items-center justify-between gap-3">
              <span class="text-[13px] text-foreground">Direction</span>
              <Select.Root
                type="single"
                bind:open={directionSelectOpen}
                value={store.sortDirection}
                onValueChange={(value) => {
                  store.sortDirection = value === 'asc' ? 'asc' : 'desc';
                  void store.reloadCached();
                }}
              >
                <Select.Trigger size="sm" class="min-w-[132px]" aria-label="Sort direction">
                  {directionLabel(store.sortDirection)}
                </Select.Trigger>
                <Select.Content>
                  <Select.Item value="asc" label={directionLabel('asc')} />
                  <Select.Item value="desc" label={directionLabel('desc')} />
                </Select.Content>
              </Select.Root>
            </div>
            <div class="flex min-h-8 items-center justify-between gap-3">
              <span class="text-[13px] text-foreground">Project</span>
              <Select.Root
                type="single"
                bind:open={projectSelectOpen}
                value={store.projectFilter || 'all'}
                onValueChange={(value) => {
                  store.projectFilter = value === 'all' ? '' : value;
                  void store.reloadCached();
                }}
              >
                <Select.Trigger size="sm" class="min-w-[132px]" aria-label="Filter tasks by project">
                  {projectFilterLabel || 'All projects'}
                </Select.Trigger>
                <Select.Content>
                  <Select.Item value="all" label="All projects" />
                  {#each store.projects as project (project.id)}
                    <Select.Item value={project.id} label={project.title} />
                  {/each}
                </Select.Content>
              </Select.Root>
            </div>
          </DropdownMenu.Content>
        </DropdownMenu.Root>
        <span class="flex-1"></span>
        <IconButton
          class="size-7"
          label="Task settings"
          side="bottom"
          onclick={() => (store.showSetup = !store.showSetup)}
        >
          <Settings2 class="size-[16px]" aria-hidden="true" />
        </IconButton>
        <IconButton
          class="size-7"
          label="Refresh tasks"
          side="bottom"
          disabled={store.refreshing || store.showSetup}
          onclick={() => void store.refresh()}
        >
          <RefreshCw class="size-[16px]" aria-hidden="true" />
        </IconButton>
      </div>
      <form class="relative" onsubmit={applySearch}>
        <Search class="pointer-events-none absolute top-1/2 left-3 size-[16px] -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
        <Input
          bind:value={store.searchDraft}
          class="h-8 rounded-full border-transparent bg-muted dark:bg-muted pr-12 pl-9 text-[13px]"
          placeholder="Search tasks"
          aria-label="Search tasks"
        />
        <span class="pointer-events-none absolute top-1/2 right-3 -translate-y-1/2 text-[12px] text-muted-foreground tabular-nums">{store.tasks.length}</span>
      </form>
    </header>

    {#if filterGroups.length > 0}
      <div class="tasks-pills px-2 pb-(--space-2)">
        <FilterPills
          label="Filter tasks"
          groups={filterGroups}
          value={store.filters}
          onChange={(next) => {
            setFilters(next);
            void store.reloadCached();
          }}
        />
      </div>
    {/if}

    {#if store.projects.length > 0 && root && !sessionProjectId && !store.projectFilter}
      <p class="mx-2 mb-2 text-xs text-muted-foreground">No Notion project matches this session. Showing all projects.</p>
    {/if}

    {#if store.showSetup}
      <NotionTaskSetupCard
        settings={store.settings}
        saving={store.saving}
        bind:dataSourceId={store.dataSourceId}
        bind:token={store.token}
        oauthAttempt={store.oauthAttempt}
        bind:oauthClaimCode={store.oauthClaimCode}
        onConnectWorkspace={() => void store.connectWorkspace()}
        onClaimOAuth={() => void store.submitOAuthClaim()}
        onCancelOAuth={() => void store.cancelOAuthAttempt()}
        onOpenUrl={openExternalNotionUrl}
        onSaveSetup={() => void store.saveSetup()}
        onDisconnect={() => void store.disconnect()}
      />
    {/if}

    {#if store.error}
      <p class="mx-2 mb-2 rounded-md border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs text-destructive">{store.error}</p>
    {/if}

    <ScrollArea class="min-h-0 flex-1" bind:viewportRef={taskViewport}>
      {#if store.loading && store.tasks.length === 0}
        <EmptyState title="Loading tasks…" body="Reading the last successful local snapshot.">
          {#snippet icon()}<WorkingSpinner size={24} />{/snippet}
        </EmptyState>
      {:else if store.tasks.length === 0}
        <EmptyState
          title={store.showSetup
            ? 'Connect Notion to see tasks'
            : filtered
              ? 'No matching tasks'
              : 'No tasks in the snapshot'}
          body={store.showSetup
            ? 'Configuration stays local to this device.'
            : filtered
              ? 'Try a different search or filter.'
              : 'Refresh to ask Notion for the latest task list.'}
        >
          {#snippet icon()}<ListTodo />{/snippet}
        </EmptyState>
      {:else}
        <div class="relative mx-2" style={`height: ${store.tasks.length * TASK_ROW_HEIGHT}px`}>
          {#each visibleTasks as task, index (task.sourceTaskId)}
            {@const title = splitTaskTitle(task.title)}
            {@const statusTone = taskStatusTone(task.status)}
            <button
              type="button"
              class="absolute inset-x-0 grid h-[60px] w-full grid-cols-[16px_minmax(0,1fr)] items-center gap-(--space-3) rounded-(--radius-md) px-(--space-2) text-left hover:bg-[var(--menu-row-hover)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
              style={`transform: translateY(${(firstTaskIndex + index) * TASK_ROW_HEIGHT}px)`}
              onclick={() => (store.selectedTask = task)}
            >
              <FileText
                class="size-[16px] stroke-[1.8]"
                style={`color: var(--color-${statusTone === 'neutral' ? 'idle' : statusTone})`}
                aria-hidden="true"
              />
              <span class="min-w-0">
                <span class="line-clamp-2 text-[13px] leading-[18px] font-medium text-foreground">{title.text}</span>
                <span class="mt-0.5 flex min-w-0 items-center gap-1.5 overflow-hidden text-[12px] leading-[16px] text-muted-foreground">
                  {#if title.key}<span class="shrink-0 tabular-nums">{title.key}</span>{/if}
                  <Chip tone={statusTone} class="text-[12px]">{task.status || 'Unspecified'}</Chip>
                  {#if task.priority}<Chip tone={taskPriorityTone(task.priority)} class="text-[12px]">{task.priority}</Chip>{/if}
                  {#if !store.projectFilter}<span class="min-w-0 truncate">{task.project || 'Unspecified project'}</span>{/if}
                </span>
              </span>
            </button>
          {/each}
          <span bind:this={taskLoadSentinel} class="absolute right-0 bottom-0 size-px" aria-hidden="true"></span>
        </div>
      {/if}
    </ScrollArea>
  </section>

  <section
    class="absolute inset-0 transition-transform duration-200 motion-reduce:transition-none {store.selectedTask ? 'translate-x-0' : 'translate-x-full'}"
    aria-hidden={store.selectedTask === null}
  >
    {#if store.selectedTask}
      {#key store.selectedTask.sourceTaskId}
        <NotionTaskViewer
          task={store.selectedTask}
          statuses={store.statuses}
          priorities={store.priorities}
          onBack={() => (store.selectedTask = null)}
          onOpenExternal={openExternalNotionUrl}
          onTaskUpdated={async (changes) => {
            store.selectedTask = store.selectedTask ? { ...store.selectedTask, ...changes } : null;
            await store.reloadCached();
          }}
        />
      {/key}
    {/if}
  </section>
</div>

<style>
  .tasks-pills {
    --secondary: var(--pill-surface, var(--color-elevated));
    --accent: var(--pill-surface-hover, rgba(255, 255, 255, 0.14));
  }
  .tasks-pills :global([role='group']) {
    scrollbar-width: none;
  }
</style>

<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import Check from '@lucide/svelte/icons/check';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import ImagePlus from '@lucide/svelte/icons/image-plus';
  import Pencil from '@lucide/svelte/icons/pencil';
  import Plus from '@lucide/svelte/icons/plus';
  import Square from '@lucide/svelte/icons/square';
  import { onDestroy, onMount } from 'svelte';

  import { isSocketAbort, SocketCallError } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { IconButton } from '@/shared/ui/icon-button';
  import { MarkdownView } from '@/shared/ui/markdown-view';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import * as Select from '@/shared/ui/select';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    wireEditableBlockKind,
    type NotionTaskBlock,
    type NotionTaskDetail,
    type NotionTaskProperty
  } from '../model/notionDetailMapper';
  import {
    appendNotionTaskImage,
    appendNotionTaskText,
    readNotionTaskDetail,
    updateNotionBlock,
    updateNotionTaskProperty,
    updateNotionTaskStatus
  } from '../model/notionTaskDetailModel';
  import {
    buildNotionTitleUpdate,
    notionErrorText,
    splitTaskTitle,
    taskPriorityTone,
    taskRefForRow,
    taskStatusTone,
    type NotionTaskRow
  } from '../model/notionTasksModel';

  let { task, statuses, priorities, onBack, onOpenExternal, onTaskUpdated }: {
    task: NotionTaskRow;
    statuses: string[];
    priorities: string[];
    onBack(): void;
    onOpenExternal(url: string): void;
    /** The task's list row changed (status, priority or title); the list reloads. */
    onTaskUpdated(changes: Partial<NotionTaskRow>): Promise<void>;
  } = $props();

  let detail = $state<NotionTaskDetail | null>(null);
  let loading = $state(true);
  let error = $state('');
  let status = $state('');
  let savingStatus = $state(false);
  const title = $derived(splitTaskTitle(task.title));
  const statusOptions = $derived([...new Set([task.status || 'Unspecified', ...statuses].filter(Boolean))]);
  const priorityOptions = $derived([...new Set([task.priority ?? '', ...priorities].filter(Boolean))]);
  const taskRef = $derived(taskRefForRow(task));
  let saving = $state(false);
  let editingBlockId = $state<string | null>(null);
  let adding = $state(false);
  let draft = $state('');
  let imageInput = $state<HTMLInputElement | null>(null);
  let statusSelectOpen = $state(false);
  let prioritySelectOpen = $state(false);
  const anySelectOpen = $derived(statusSelectOpen || prioritySelectOpen);
  const scope = createAbortScope();
  let disposed = false;

  function closeSelects(): void {
    statusSelectOpen = false;
    prioritySelectOpen = false;
  }

  async function load(): Promise<void> {
    const signal = scope.next();
    try {
      detail = await readNotionTaskDetail(taskRef, signal);
    } catch (cause) {
      if (!signal.aborted && !disposed && !isSocketAbort(cause)) {
        error = notionErrorText(cause);
      }
    } finally {
      if (!signal.aborted && !disposed) loading = false;
    }
  }

  async function reloadAfterConflict(signal: AbortSignal): Promise<void> {
    try {
      detail = await readNotionTaskDetail(taskRef, signal);
    } catch {
      // Keep original conflict error visible if refresh also fails.
    }
  }

  async function changeStatus(nextStatus: string): Promise<void> {
    if (!nextStatus || nextStatus === status || savingStatus || !detail) return;
    const previousStatus = status;
    status = nextStatus;
    savingStatus = true;
    error = '';
    const signal = scope.signal;
    try {
      await updateNotionTaskStatus(taskRef, nextStatus, detail.revision, signal);
      if (signal.aborted || disposed) return;
      await onTaskUpdated({ status: nextStatus });
      if (signal.aborted || disposed) return;
      detail = await readNotionTaskDetail(taskRef, signal);
    } catch (cause) {
      if (!signal.aborted && !disposed && !isSocketAbort(cause)) {
        status = previousStatus;
        error = notionErrorText(cause);
        if (cause instanceof SocketCallError && cause.code === 'notion_changed') {
          await reloadAfterConflict(signal);
        }
      }
    } finally {
      if (!signal.aborted && !disposed) savingStatus = false;
    }
  }

  /** Run one edit, then read the page again so it shows what Notion saved. */
  async function save(
    edit: (signal: AbortSignal) => Promise<unknown>,
    changes: Partial<NotionTaskRow> | undefined = undefined
  ): Promise<boolean> {
    if (saving) return false;
    saving = true;
    error = '';
    const signal = scope.signal;
    try {
      await edit(signal);
      if (signal.aborted || disposed) return false;
      if (changes) await onTaskUpdated(changes);
      if (signal.aborted || disposed) return false;
      detail = await readNotionTaskDetail(taskRef, signal);
      return true;
    } catch (cause) {
      if (!signal.aborted && !disposed && !isSocketAbort(cause)) {
        error = notionErrorText(cause);
        if (cause instanceof SocketCallError && cause.code === 'notion_changed') {
          await reloadAfterConflict(signal);
        }
      }
      return false;
    } finally {
      if (!signal.aborted && !disposed) saving = false;
    }
  }

  async function saveTitle(node: HTMLElement): Promise<void> {
    const plan = buildNotionTitleUpdate(task, node.textContent ?? '');
    if (!plan || !detail) {
      node.textContent = title.text;
      return;
    }
    const revision = detail.revision;
    const saved = await save(
      (signal) => updateNotionTaskProperty(taskRef, 'title', plan.wireTitle, revision, signal),
      { title: plan.displayTitle, titleHasKeyPrefix: plan.titleHasKeyPrefix }
    );
    if (!saved && !disposed) node.textContent = title.text;
  }

  function titleKeydown(event: KeyboardEvent & { currentTarget: HTMLElement }): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      event.currentTarget.blur();
    } else if (event.key === 'Escape') {
      event.currentTarget.textContent = title.text;
      event.currentTarget.blur();
    }
  }

  function startEditing(block: NotionTaskBlock): void {
    adding = false;
    editingBlockId = block.id;
    draft = block.plainText;
  }

  async function saveBlock(block: NotionTaskBlock): Promise<void> {
    if (!detail) return;
    if (draft === block.plainText) {
      editingBlockId = null;
      return;
    }
    const revision = detail.revision;
    if (await save((signal) => updateNotionBlock(taskRef, block, { markdown: draft }, revision, signal))) {
      editingBlockId = null;
    }
  }

  async function addText(): Promise<void> {
    if (!draft.trim()) {
      adding = false;
      return;
    }
    if (await save((signal) => appendNotionTaskText(taskRef, draft, signal))) {
      adding = false;
    }
  }

  function addImage(file: File | undefined): void {
    if (file?.type.startsWith('image/')) {
      void save((signal) => appendNotionTaskImage(taskRef, file, signal));
    }
  }

  /** A screenshot pasted anywhere on the page (outside a text box) is added to the end. */
  function pasteImage(event: ClipboardEvent): void {
    const file = [...(event.clipboardData?.files ?? [])].find((candidate) => candidate.type.startsWith('image/'));
    if (!file) return;
    event.preventDefault();
    addImage(file);
  }

  function focusOnMount(node: HTMLTextAreaElement): void {
    node.focus();
  }

  /** Dates read in the reader's locale; a date with no time is not shifted by time zone. */
  function formatDate(value: string): string {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return value;
    return value.includes('T')
      ? date.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
      : date.toLocaleDateString(undefined, { dateStyle: 'medium', timeZone: 'UTC' });
  }

  /** A numbered item counts up from the first numbered item directly above it. */
  function listNumber(siblings: NotionTaskBlock[], index: number): number {
    let start = index;
    while (start > 0 && siblings[start - 1].kind === 'numbered_list_item') start -= 1;
    return index - start + 1;
  }

  function headingMarkdown(block: NotionTaskBlock): string {
    const level = { heading_1: 1, heading_2: 2, heading_3: 3 }[block.kind];
    return level ? `${'#'.repeat(level)} ${block.markdown}` : block.markdown;
  }

  onMount(() => {
    status = task.status || 'Unspecified';
    void load();
  });
  onDestroy(() => {
    disposed = true;
    scope.dispose();
    detail = null;
  });
</script>

{#snippet markdown(text: string)}
  <MarkdownView {text} />
{/snippet}

{#snippet editor(onSave: () => void, onCancel: () => void)}
  <div class="grid gap-2">
    <textarea
      bind:value={draft}
      use:focusOnMount
      rows={Math.min(12, draft.split('\n').length + 1)}
      class="w-full resize-y rounded-(--radius-md) border border-border bg-background px-2 py-1.5 font-mono text-[13px] text-foreground"
      aria-label="Block text (Markdown)"
      onkeydown={(event) => {
        if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
          event.preventDefault();
          onSave();
        } else if (event.key === 'Escape') {
          event.stopPropagation();
          onCancel();
        }
      }}
    ></textarea>
    <div class="flex items-center gap-2">
      <Button size="sm" onclick={onSave} disabled={saving}>{#if saving}<WorkingSpinner size={12} />{/if}Save</Button>
      <Button size="sm" variant="ghost" onclick={onCancel} disabled={saving}>Cancel</Button>
      <span class="text-[12px] text-muted-foreground">⌘↵ to save · Esc to cancel</span>
    </div>
  </div>
{/snippet}

{#snippet blockText(block: NotionTaskBlock, text: string)}
  {#if editingBlockId === block.id}
    {@render editor(() => void saveBlock(block), () => (editingBlockId = null))}
  {:else}
    <div class="group/text relative min-w-0">
      {@render markdown(text)}
      {#if wireEditableBlockKind(block.kind) !== null}
        <button
          type="button"
          class="absolute top-0 right-0 rounded-(--radius-sm) bg-background p-1 text-muted-foreground opacity-0 group-hover/text:opacity-100 focus-visible:opacity-100 hover:text-foreground"
          aria-label="Edit this block"
          onclick={() => startEditing(block)}
          disabled={saving}
        ><Pencil class="size-3.5" /></button>
      {/if}
    </div>
  {/if}
{/snippet}

{#snippet blockList(blocks: NotionTaskBlock[])}
  {#each blocks as block, index (block.id)}
    {@render blockView(block, blocks, index)}
  {/each}
{/snippet}

{#snippet blockView(block: NotionTaskBlock, siblings: NotionTaskBlock[], index: number)}
  {#if block.kind === 'toggle'}
    <details class="task-block toggle">
      <summary class="flex cursor-pointer list-none items-start gap-1">
        <ChevronRight class="chevron mt-[3px] size-4 shrink-0 text-muted-foreground" />
        <div class="min-w-0 flex-1">{@render blockText(block, block.markdown)}</div>
      </summary>
      {#if block.children.length > 0}<div class="pl-5">{@render blockList(block.children)}</div>{/if}
    </details>
  {:else if block.kind === 'callout'}
    <div class="task-block flex gap-3 rounded-(--radius-md) border border-border bg-card px-4 py-3">
      {#if block.icon}<span class="shrink-0 text-base leading-6" aria-hidden="true">{block.icon}</span>{/if}
      <div class="min-w-0 flex-1">
        {@render blockText(block, block.markdown)}
        {@render blockList(block.children)}
      </div>
    </div>
  {:else if block.kind === 'bulleted_list_item' || block.kind === 'numbered_list_item' || block.kind === 'to_do'}
    <div class="task-block grid grid-cols-[1.5rem_minmax(0,1fr)]">
      {#if block.kind === 'to_do'}
        <button
          type="button"
          class="flex h-6 items-center justify-center text-muted-foreground hover:text-foreground"
          aria-label={block.checked ? 'Mark not done' : 'Mark done'}
          disabled={saving || !detail}
          onclick={() => {
            if (!detail) return;
            const revision = detail.revision;
            void save((signal) => updateNotionBlock(taskRef, block, { checked: !block.checked }, revision, signal));
          }}
        >
          {#if block.checked}<Check class="size-4 text-primary" />{:else}<Square class="size-4" />{/if}
        </button>
      {:else}
        <span class="flex justify-center leading-6 text-muted-foreground" aria-hidden="true">
          {#if block.kind === 'bulleted_list_item'}•{:else}{listNumber(siblings, index)}.{/if}
        </span>
      {/if}
      <div class="min-w-0" class:checked-off={block.kind === 'to_do' && block.checked}>
        {@render blockText(block, block.markdown)}
        {@render blockList(block.children)}
      </div>
    </div>
  {:else if block.kind === 'quote'}
    <blockquote class="task-block border-l-2 border-border pl-4">
      {@render blockText(block, block.markdown)}
      {@render blockList(block.children)}
    </blockquote>
  {:else if block.kind === 'divider'}
    <hr class="task-block my-2 border-border" />
  {:else if block.kind === 'image' && block.imageUrl}
    <figure class="task-block my-2 flex flex-col gap-1">
      <img
        src={block.imageUrl}
        alt={block.imageCaption || 'Task image'}
        class="max-h-96 max-w-full rounded-(--radius-md) border border-border object-contain"
        loading="lazy"
      />
      {#if block.imageCaption}
        <figcaption class="text-xs text-muted-foreground">{block.imageCaption}</figcaption>
      {/if}
    </figure>
  {:else if !block.markdown.trim()}
    <div class="task-block h-6" aria-hidden="true"></div>
  {:else}
    <div class="task-block" class:pt-3={block.kind.startsWith('heading_')}>
      {@render blockText(block, headingMarkdown(block))}
      {#if block.children.length > 0}<div class="pl-6">{@render blockList(block.children)}</div>{/if}
    </div>
  {/if}
{/snippet}

{#snippet propertyValue(property: NotionTaskProperty)}
  {#if property.name === 'Status' && (property.kind === 'status' || property.kind === 'select')}
    <Select.Root
      type="single"
      bind:open={statusSelectOpen}
      value={status}
      onValueChange={(value) => void changeStatus(value)}
      disabled={savingStatus}
    >
      <Select.Trigger size="sm" class="h-auto border-0 bg-transparent p-0 hover:bg-transparent dark:bg-transparent" aria-label="Change task status">
        {#if savingStatus}<WorkingSpinner size={12} />Saving…{:else}<Chip tone={taskStatusTone(status)}>{status}</Chip>{/if}
      </Select.Trigger>
      <Select.Content>
        {#each statusOptions as option (option)}<Select.Item value={option} label={option} />{/each}
      </Select.Content>
    </Select.Root>
  {:else if property.name === 'Priority' && property.kind === 'select'}
    <Select.Root
      type="single"
      bind:open={prioritySelectOpen}
      value={task.priority ?? ''}
      onValueChange={(value) => {
        if (!detail) return;
        const revision = detail.revision;
        void save(
          (signal) => updateNotionTaskProperty(taskRef, 'Priority', value, revision, signal),
          { priority: value }
        );
      }}
      disabled={saving}
    >
      <Select.Trigger size="sm" class="h-auto border-0 bg-transparent p-0 hover:bg-transparent dark:bg-transparent" aria-label="Change task priority">
        {#if task.priority}<Chip tone={taskPriorityTone(task.priority)}>{task.priority}</Chip>{:else}<span class="text-muted-foreground">Empty</span>{/if}
      </Select.Trigger>
      <Select.Content>
        {#each priorityOptions as option (option)}<Select.Item value={option} label={option} />{/each}
      </Select.Content>
    </Select.Root>
  {:else if property.values.length === 0}
    <span class="text-muted-foreground">Empty</span>
  {:else if property.kind === 'select' || property.kind === 'multi_select'}
    <span class="flex flex-wrap gap-1">
      {#each property.values as value (value)}
        <Chip tone={property.name === 'Priority' ? taskPriorityTone(value) : 'neutral'}>{value}</Chip>
      {/each}
    </span>
  {:else if property.kind === 'checkbox'}
    {#if property.values[0] === 'true'}<Check class="size-4 text-primary" />{:else}<Square class="size-4 text-muted-foreground" />{/if}
  {:else if property.kind === 'date' || property.kind === 'created_time' || property.kind === 'last_edited_time'}
    <span>{property.values.map(formatDate).join(' → ')}</span>
  {:else}
    <span class="flex flex-wrap gap-x-2 gap-y-1">
      {#each property.values as value, index (index)}
        {@const link = property.links[index]}
        {#if link}
          <button type="button" class="p-0 text-left text-(--color-accent) underline underline-offset-2" onclick={() => onOpenExternal(link)}>{value}</button>
        {:else}
          <span>{value}{index < property.values.length - 1 ? ',' : ''}</span>
        {/if}
      {/each}
    </span>
  {/if}
{/snippet}

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape' && anySelectOpen) {
      event.stopPropagation();
      closeSelects();
    }
  }}
/>

{#if anySelectOpen}
  <Select.Portal>
    <div
      class="dismiss-backdrop"
      style="z-index: 249; pointer-events: auto;"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        closeSelects();
      }}
    ></div>
  </Select.Portal>
{/if}

<div class="flex h-full min-h-0 min-w-0 flex-col overflow-hidden bg-background">
  <header class="flex items-center gap-(--space-2) border-b border-border px-(--space-2) py-(--space-2)">
    <IconButton label="Back to tasks" onclick={onBack}><ArrowLeft /></IconButton>
    <p class="min-w-0 flex-1 truncate text-(length:--text-quiet) text-muted-foreground">{task.project || 'Task'}</p>
    <IconButton label="Task actions" disabled><Ellipsis /></IconButton>
    <IconButton label="Open in Notion" onclick={() => onOpenExternal(task.sourceUrl)}>
      <ExternalLink />
    </IconButton>
  </header>

  <ScrollArea class="min-h-0 flex-1">
    <article class="selectable task-page mx-auto w-full min-w-0 max-w-[820px] px-(--space-4) pt-(--space-4) pb-(--space-5) outline-none" tabindex="-1" onpaste={pasteImage}>
      {#if title.key}<p class="font-mono text-(length:--text-quiet) text-muted-foreground">{title.key}</p>{/if}
      <h1
        class="mt-0.5 rounded-(--radius-sm) text-[20px] leading-snug font-semibold text-foreground outline-none [overflow-wrap:anywhere] focus:bg-muted/40"
        contenteditable="plaintext-only"
        spellcheck="false"
        aria-label="Task title"
        onkeydown={titleKeydown}
        onblur={(event) => void saveTitle(event.currentTarget)}
      >{title.text}</h1>

      {#if error}
        <p class="mt-4 rounded-md border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm text-destructive">{error}</p>
      {/if}

      {#if loading}
        <p class="mt-(--space-5) text-(length:--text-heading) text-muted-foreground"><WorkingSpinner size={14} /> Loading task…</p>
      {:else if detail}
        <dl class="mt-(--space-3) grid grid-cols-[fit-content(9rem)_minmax(0,1fr)] gap-x-(--space-3) gap-y-0.5 text-[13px]">
          {#each detail.properties as property (property.name)}
            <dt class="truncate leading-6 text-muted-foreground">{property.name}</dt>
            <dd class="flex min-h-6 min-w-0 items-center text-foreground [overflow-wrap:anywhere]">{@render propertyValue(property)}</dd>
          {/each}
        </dl>

        <hr class="my-(--space-3) border-border" />

        {#if detail.body.length === 0}
          <p class="text-(length:--text-heading) text-muted-foreground">This task has no additional notes.</p>
        {:else}
          <div class="min-w-0 text-foreground [overflow-wrap:anywhere]">{@render blockList(detail.body)}</div>
        {/if}

        <div class="mt-3">
          {#if adding}
            {@render editor(() => void addText(), () => (adding = false))}
          {:else}
            <div class="flex items-center gap-1">
              <Button variant="ghost" size="sm" disabled={saving} onclick={() => { editingBlockId = null; draft = ''; adding = true; }}><Plus />Add text</Button>
              <Button variant="ghost" size="sm" disabled={saving} onclick={() => imageInput?.click()}><ImagePlus />Add image</Button>
              {#if saving}<span class="text-[12px] text-muted-foreground"><WorkingSpinner size={12} /> Saving…</span>{/if}
            </div>
            <input
              bind:this={imageInput}
              type="file"
              accept="image/png,image/jpeg,image/gif,image/webp"
              class="hidden"
              onchange={(event) => {
                addImage(event.currentTarget.files?.[0]);
                event.currentTarget.value = '';
              }}
            />
          {/if}
        </div>

        {#if detail.commentsUnavailable}
          <p class="mt-(--space-4) text-xs text-muted-foreground">Comments are not accessible with this Notion integration.</p>
        {:else if detail.comments.length > 0}
          <section class="mt-(--space-6) border-t border-border pt-(--space-4)" aria-label="Comments">
            <h2 class="text-[13px] font-semibold text-muted-foreground">Comments</h2>
            {#each detail.comments as comment, index (index)}
              <div class="mt-3">
                <p class="text-[13px]">
                  <strong class="font-semibold text-foreground">{comment.author}</strong>
                  <span class="ml-2 text-muted-foreground">{formatDate(comment.created)}</span>
                </p>
                <div class="mt-1">{@render markdown(comment.text)}</div>
              </div>
            {/each}
          </section>
        {/if}
      {/if}
    </article>
  </ScrollArea>
</div>

<style>
  .task-page .task-block + .task-block {
    margin-top: 4px;
  }
  .task-page :global(details[open] > summary .chevron) {
    transform: rotate(90deg);
  }
  .task-page summary::-webkit-details-marker {
    display: none;
  }
  .checked-off {
    color: var(--color-text-3);
    text-decoration: line-through;
  }
</style>

<!--
  Agent-to-agent messages as a list plus a reader. The drawer shows one session's
  messages (to it, from it, or inside a run it started); the full screen shows every
  machine's, with search, sort and filters. The backend does all filtering and paging,
  and the Engine `messages` stream reloads the list while it is visible.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Bot from '@lucide/svelte/icons/bot';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import Search from '@lucide/svelte/icons/search';
  import Workflow from '@lucide/svelte/icons/workflow';
  import X from '@lucide/svelte/icons/x';

  import { machineDirectoryStore } from '@/entities/machine';
  import { sessionDirectoryStore } from '@/entities/session';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import * as Card from '@/shared/ui/card';
  import { Chip, type ChipTone } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import * as Select from '@/shared/ui/select';
  import { listAgentMailPage, readAgentMailBody } from '../api/agentMailClient';
  import { agentMailReloadLimit, resolveAgentMailSession } from '../model/agentMailModel.svelte';
  import {
    formatAgentMailReceiptLabel,
    type AgentMailCut,
    type AgentMailItem,
    type AgentMailQueryFilter,
    type AgentMailReceipt,
    type AgentMailSort,
    type AgentMailStatusFilter
  } from '../model/agentMailRecords';

  interface Props {
    visible: boolean;
    layout: 'drawer' | 'screen';
    /** The drawer's session; the screen ignores it and shows every session. */
    session: string | null;
    /** Owning machine for the drawer's session (defaults to local engine machine). */
    sessionMachine?: string | null;
    /** The screen's run filter, and its name for the chip. */
    runId?: string | null;
    runMachine?: string | null;
    runLabel?: string;
    onClearRun?: () => void;
    /** A message's run was picked in the reader. */
    onShowRun: (runId: string, label: string, runMachine?: string | null) => void;
    /** A visible list finished loading, so its messages count as read. */
    onSeen?: (cut?: AgentMailCut[]) => void;
    /** A sender's or receiver's chat actually opened. */
    onOpened?: () => void;
  }

  let {
    visible,
    layout,
    session,
    sessionMachine = null,
    runId = null,
    runMachine = null,
    runLabel = '',
    onClearRun,
    onShowRun,
    onSeen,
    onOpened
  }: Props = $props();

  const LIMIT = 100;
  const RECEIPT_TONE: Record<AgentMailReceipt, ChipTone> = {
    queued: 'live',
    held: 'attention',
    next_turn: 'live',
    delivered: 'good',
    failed: 'bad',
    expired: 'neutral'
  };
  const SORTS: { value: AgentMailSort; label: string }[] = [
    { value: 'time', label: 'Newest first' },
    { value: 'sender', label: 'Sender A–Z' },
    { value: 'receiver', label: 'Receiver A–Z' }
  ];
  const STATUSES: { value: AgentMailStatusFilter; label: string }[] = [
    { value: 'all', label: 'Any status' },
    { value: 'queued', label: 'Queued' },
    { value: 'held', label: 'Held' },
    { value: 'delivered_to_turn', label: 'Delivered' },
    { value: 'next_turn', label: 'Next turn' },
    { value: 'failed', label: 'Failed' }
  ];
  const timeFmt = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  const clockFmt = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' });
  const stampFmt = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
  const dayFmt = new Intl.DateTimeFormat(undefined, { weekday: 'long', month: 'short', day: 'numeric' });

  let messages = $state<AgentMailItem[]>([]);
  let selected = $state<AgentMailItem | null>(null);
  let nextCursor = $state<string | null>(null);
  let loading = $state(false);
  let bodyLoading = $state(false);
  let error = $state('');
  let search = $state('');
  let sort = $state<AgentMailSort>('time');
  let machine = $state('all');
  let status = $state<AgentMailStatusFilter>('all');

  const loadScope = createAbortScope();
  const bodyScope = createAbortScope();
  let queryPending = false;
  let lastStreamRevision = -1;

  const localMachine = $derived(socketConnectionStore.localEngineMachine);
  const remoteMachines = $derived(machineDirectoryStore.list.filter((m) => m.name && m.name !== 'local'));
  const waiting = $derived(layout === 'drawer' && !session);

  function keyOf(item: AgentMailItem): string {
    return `${item.originMachine}:${item.id}`;
  }

  function criteria(): Omit<AgentMailQueryFilter, 'limit' | 'after'> {
    if (layout === 'drawer') {
      const resolvedMachine = sessionMachine || localMachine || 'local';
      return {
        session: session ? { machine: resolvedMachine, id: session } : null
      };
    }
    const resolvedRunMachine = runId ? (runMachine || localMachine || 'local') : null;
    const resolvedMachine =
      machine === 'all' ? null : machine === 'local' ? (localMachine || null) : machine;
    return {
      runId,
      runMachine: resolvedRunMachine,
      machine: resolvedMachine,
      status: status === 'all' ? null : status,
      search: search.trim(),
      sort
    };
  }

  // Every change of search, sort or filter starts a new first page and cancels the one before.
  $effect(() => {
    if (!visible || waiting || !localMachine) return;
    const filter = criteria();
    untrack(() => {
      if (layout === 'drawer') {
        messages = [];
        selected = null;
        nextCursor = null;
      }
      start('query', filter);
    });
    return () => {
      loadScope.next();
    };
  });

  // Watch the Engine `messages` stream while visible so live messages reload the view.
  $effect(() => {
    if (!visible || waiting || !localMachine) return;
    const targetMachine = localMachine;
    return untrack(() => {
      const stopWatch = engineStreamStore.watchScope({ machine: targetMachine, topic: 'messages', key: null });
      const stopReconnect = socketConnectionStore.onReconnected(() => start('live', criteria()));
      return () => {
        stopReconnect();
        stopWatch();
        loadScope.next();
        bodyScope.next();
      };
    });
  });

  $effect(() => {
    if (!visible || waiting || !localMachine) return;
    const rev = engineStreamStore.revision;
    const count = engineStreamStore.topicItems('messages').length;
    void count;
    untrack(() => {
      if (lastStreamRevision === -1) {
        lastStreamRevision = rev;
        return;
      }
      if (rev !== lastStreamRevision) {
        lastStreamRevision = rev;
        start('live', criteria());
      }
    });
  });

  function start(mode: 'query' | 'live' | 'older', filter: Omit<AgentMailQueryFilter, 'limit' | 'after'>): void {
    const signal = loadScope.next();
    if (mode === 'query') queryPending = true;
    void load(mode, filter, signal);
  }

  async function load(
    mode: 'query' | 'live' | 'older',
    filter: Omit<AgentMailQueryFilter, 'limit' | 'after'>,
    signal: AbortSignal
  ): Promise<void> {
    loading = true;
    error = '';
    const limit = mode === 'live' ? agentMailReloadLimit(messages.length) : LIMIT;
    const after = mode === 'older' ? nextCursor : null;
    try {
      const page = await listAgentMailPage(
        { ...filter, after, limit },
        { signal, key: `agent-mail:${layout}` }
      );
      if (signal.aborted) return;
      messages = mode === 'older' ? [...messages, ...page.items] : page.items;
      nextCursor = page.next;
      const newCriteria = mode !== 'older' && queryPending;
      if (mode !== 'older') queryPending = false;
      if (selected) {
        const current = keyOf(selected);
        const fresh = page.items.find((item) => keyOf(item) === current);
        if (fresh) {
          selected = selected.bodyLoaded ? { ...fresh, body: selected.body, bodyLoaded: true } : fresh;
        } else if (newCriteria) {
          selected = null;
        }
      }
      onSeen?.(page.cut);
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        error = `Could not load messages: ${cause instanceof Error ? cause.message : String(cause)}`;
      }
    }
    if (!signal.aborted) loading = false;
  }

  async function selectMessage(item: AgentMailItem): Promise<void> {
    selected = item;
    if (!item.bodyAvailable || item.bodyLoaded) return;
    const signal = bodyScope.next();
    bodyLoading = true;
    try {
      const fullText = await readAgentMailBody(
        { messageId: item.storageId, machine: item.storageMachine },
        { signal }
      );
      if (signal.aborted || !selected || keyOf(selected) !== keyOf(item)) return;
      if (fullText !== null) {
        selected = { ...selected, body: fullText, bodyLoaded: true };
      }
    } catch {
      // Keep the preview text if the full body cannot be loaded.
    }
    if (!signal.aborted) bodyLoading = false;
  }

  /** A sender's label without the trailing `[owned id]` it carries for replies. */
  function senderName(label: string): string {
    return label.replace(/ \[[^\]]*\]$/, '');
  }

  function machineName(id: string): string {
    if (!id || id === 'local' || id === localMachine) return 'This machine';
    return remoteMachines.find((m) => m.name === id)?.name ?? id;
  }

  function runName(id: string): string {
    return `Run ${id.replace(/^workflow-run-/, '').slice(0, 8)}`;
  }

  const groups = $derived.by(() => {
    const today = new Date().setHours(0, 0, 0, 0);
    const out: { key: string; label: string; items: AgentMailItem[] }[] = [];
    for (const item of messages) {
      const label =
        layout === 'screen' && sort === 'sender'
          ? senderName(item.senderName)
          : layout === 'screen' && sort === 'receiver'
            ? item.receiver
            : item.createdAtMs >= today
              ? 'Today'
              : item.createdAtMs >= today - 86_400_000
                ? 'Yesterday'
                : dayFmt.format(item.createdAtMs);
      const last = out.at(-1);
      if (last?.label === label) last.items.push(item);
      else out.push({ key: `${out.length}:${label}`, label, items: [item] });
    }
    return out;
  });

  function tagged(text: string): { tag: string; text: string } {
    const match = /^\[([^\]]+)\]\s*/.exec(text);
    return match ? { tag: match[1], text: text.slice(match[0].length) } : { tag: '', text };
  }

  function openSession(identity: string, fallbackSessionId: string | null, fallbackMachine: string): void {
    const resolved = resolveAgentMailSession(identity, sessionDirectoryStore.list, localMachine);
    const id = resolved?.id ?? fallbackSessionId;
    if (!id) {
      error = 'Could not open session: That session is not available on that machine.';
      return;
    }
    const targetMachine =
      resolved?.machine ?? (fallbackMachine && fallbackMachine !== localMachine && fallbackMachine !== 'local' ? fallbackMachine : null);
    workbenchNavigationStore.jumpToSession({ id, machine: targetMachine, title: resolved?.title ?? null });
    onOpened?.();
  }
</script>

{#snippet avatar(item: AgentMailItem, size: string)}
  <span class={['flex shrink-0 items-center justify-center rounded-full bg-foreground/10 text-[var(--color-text-2)]', size]} aria-hidden="true">
    {#if item.fromOwnedId.startsWith('workflow:')}<Workflow />{:else}<Bot />{/if}
  </span>
{/snippet}

{#snippet tag(text: string)}
  <span class="inline-flex h-5 shrink-0 items-center rounded-md bg-foreground/10 px-1.5 text-sm leading-none font-medium text-[var(--color-text-2)]">{text}</span>
{/snippet}

{#snippet preview(item: AgentMailItem)}
  {@const body = tagged(item.body)}
  <span class="flex min-w-0 items-center gap-1.5">
    {#if item.receipt !== 'delivered'}<Chip tone={RECEIPT_TONE[item.receipt]}>{formatAgentMailReceiptLabel(item.receipt)}</Chip>{/if}
    {#if body.tag}{@render tag(body.tag)}{/if}
    <span class="min-w-0 truncate text-[13px] text-[var(--color-text-2)]">{body.text}</span>
  </span>
{/snippet}

{#snippet detail(label: string, value: string, action: { text: string; run: () => void } | undefined = undefined)}
  <div class="flex min-h-9 min-w-0 items-center gap-3 rounded-lg px-2 py-1">
    <span class={['shrink-0 text-sm text-[var(--color-text-2)]', layout === 'screen' ? 'w-16' : 'w-10']}>{label}</span>
    <span class="line-clamp-2 min-w-0 flex-1 text-[13px] [overflow-wrap:anywhere]" title={value}>{value}</span>
    {#if action}<Button size="sm" variant="ghost" onclick={action.run}>{action.text}</Button>{/if}
  </div>
{/snippet}

{#snippet reader(item: AgentMailItem)}
  {@const body = tagged(item.body)}
  {@const surface = layout === 'screen' ? 'bg-card' : 'bg-foreground/8'}
  <div class={['flex min-w-0 flex-col', layout === 'screen' ? 'gap-4' : 'gap-2 px-2 pb-2']} data-testid="agent-message-reader">
    <Card.Root size={layout === 'screen' ? 'default' : 'sm'} class={surface}>
      <Card.Header>
        <div class="flex min-w-0 items-start gap-3">
          {@render avatar(item, layout === 'screen' ? 'size-10 [&>svg]:size-5' : 'size-8 [&>svg]:size-4')}
          <div class="flex min-w-0 flex-1 flex-col gap-0.5">
            <h3 class={['leading-snug font-semibold [overflow-wrap:anywhere]', layout === 'screen' ? 'text-(length:--text-heading)' : 'text-(length:--text-body)']} title={item.senderName}>{senderName(item.senderName)}</h3>
            <p class="line-clamp-2 text-(length:--text-quiet) text-[var(--color-text-2)] [overflow-wrap:anywhere]">to {item.receiver}</p>
          </div>
        </div>
      </Card.Header>
      <Card.Content class="flex min-w-0 flex-col gap-3">
        <div class="flex min-w-0 flex-wrap items-center gap-1.5">
          <Chip tone={RECEIPT_TONE[item.receipt]}>{formatAgentMailReceiptLabel(item.receipt)}</Chip>
          {#if body.tag}{@render tag(body.tag)}{/if}
          {#if bodyLoading}<span class="text-xs text-[var(--color-text-3)]">Loading full text…</span>{/if}
        </div>
        {#if body.text}
          <p class="text-(length:--text-body) leading-relaxed [overflow-wrap:anywhere] whitespace-pre-wrap">{body.text}</p>
        {/if}
        {#if item.reason}
          <p class="text-xs text-destructive">{item.reason}</p>
        {/if}
      </Card.Content>
    </Card.Root>

    <Card.Root size="sm" class={['gap-1', surface]}>
      <Card.Header><h4 class="text-[13px] leading-tight font-semibold">Details</h4></Card.Header>
      <Card.Content class="flex flex-col px-1">
        {@render detail(
          'From',
          senderName(item.senderName),
          item.fromOwnedId.startsWith('workflow:') || !item.fromSessionId
            ? undefined
            : { text: 'Open chat', run: () => openSession(item.fromOwnedId, item.fromSessionId, item.senderMachine) }
        )}
        {@render detail('To', item.receiver, {
          text: 'Open chat',
          run: () => openSession(item.toOwnedId, item.toSessionId, item.recipientMachine)
        })}
        {#if item.runId}
          {@const run = item.runId}
          {@render detail('Run', runName(run), {
            text: 'Show run',
            run: () => onShowRun(run, runName(run), item.runMachine)
          })}
        {/if}
        {@render detail('Sent', `${timeFmt.format(item.createdAtMs)} · ${machineName(item.machine)}`)}
      </Card.Content>
    </Card.Root>
  </div>
{/snippet}

<div class="flex h-full min-h-0 flex-col" data-testid="agent-messages">
  {#if layout === 'screen'}
    <div class="flex min-w-0 flex-wrap items-center gap-2 pb-4">
      <div class="relative">
        <Search class="pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2 text-[var(--color-text-3)]" aria-hidden="true" />
        <Input class="w-80 pl-8" placeholder="Search sender, receiver or text" aria-label="Search messages" bind:value={search} />
      </div>
      <Select.Root type="single" value={sort} onValueChange={(value) => (sort = value as AgentMailSort)}>
        <Select.Trigger size="sm" aria-label="Sort">{SORTS.find((item) => item.value === sort)?.label}</Select.Trigger>
        <Select.Content>
          <Select.Group>
            {#each SORTS as item (item.value)}<Select.Item value={item.value} label={item.label} />{/each}
          </Select.Group>
        </Select.Content>
      </Select.Root>
      <Select.Root type="single" bind:value={machine}>
        <Select.Trigger size="sm" aria-label="Machine">{machine === 'all' ? 'All machines' : machineName(machine)}</Select.Trigger>
        <Select.Content>
          <Select.Group>
            <Select.Item value="all" label="All machines" />
            <Select.Item value="local" label="This machine" />
            {#each remoteMachines as profile (profile.name)}<Select.Item value={profile.name} label={profile.name} />{/each}
          </Select.Group>
        </Select.Content>
      </Select.Root>
      <Select.Root type="single" value={status} onValueChange={(value) => (status = value as AgentMailStatusFilter)}>
        <Select.Trigger size="sm" aria-label="Status">{STATUSES.find((item) => item.value === status)?.label}</Select.Trigger>
        <Select.Content>
          <Select.Group>
            {#each STATUSES as item (item.value)}<Select.Item value={item.value} label={item.label} />{/each}
          </Select.Group>
        </Select.Content>
      </Select.Root>
      {#if runId}
        <span class="flex min-w-0 items-center gap-0.5 rounded-full bg-secondary py-0.5 pr-0.5 pl-2.5 text-sm">
          <span class="truncate">{runLabel}</span>
          <IconButton label="Show messages from every run" size="xs" onclick={() => onClearRun?.()}><X /></IconButton>
        </span>
      {/if}
      <span class="ml-auto text-sm text-[var(--color-text-2)] tabular-nums">
        {messages.length}{nextCursor ? '+' : ''} {messages.length === 1 ? 'message' : 'messages'}
      </span>
    </div>
  {/if}
  {#if error}<p role="alert" class="px-3 py-2 text-sm text-destructive">{error}</p>{/if}

  {#if waiting}
    <EmptyState title="Select a session" body="Its messages, and those in runs it started, appear here." />
  {:else}
    <div class={layout === 'screen'
      ? 'grid min-h-0 flex-1 grid-cols-[minmax(0,412px)_minmax(0,1fr)] gap-3'
      : 'flex min-h-0 flex-1 flex-col'}>
      <div class="flex min-h-0 flex-1 flex-col">
        {#if messages.length === 0}
          <EmptyState title={loading ? 'Loading messages' : 'No messages yet.'}>
            {#snippet icon()}<MessageSquare />{/snippet}
          </EmptyState>
        {:else}
          <ScrollArea class="min-h-0 flex-1">
            <div class={['flex min-w-0 flex-col', layout === 'screen' ? 'gap-4 pr-3 pb-1' : 'gap-3 px-2 pb-2']}>
              {#each groups as group (group.key)}
                <Card.Root size="sm" class={['gap-1 pb-0.5', layout === 'screen' ? 'bg-card' : 'bg-foreground/8']}>
                  <Card.Header>
                    <div class="flex min-w-0 items-center gap-2">
                      <h3 class="min-w-0 flex-1 truncate text-[13px] leading-tight font-semibold">{group.label}</h3>
                      <Chip tone="count">{group.items.length}</Chip>
                    </div>
                  </Card.Header>
                  <ul class="flex flex-col gap-0.5 px-1">
                    {#each group.items as item (keyOf(item))}
                      <li class="[contain-intrinsic-size:auto_68px] [content-visibility:auto]">
                        <button
                          type="button"
                          class={['flex w-full min-w-0 items-start gap-3 rounded-lg px-2 py-2 text-left outline-none transition-colors focus-visible:ring-3 focus-visible:ring-ring/50',
                            selected && keyOf(selected) === keyOf(item) ? 'bg-secondary' : 'hover:bg-accent/60']}
                          aria-pressed={selected !== null && keyOf(selected) === keyOf(item)}
                          onclick={() => void selectMessage(item)}
                        >
                          {@render avatar(item, 'mt-0.5 size-8 [&>svg]:size-4')}
                          <span class="flex min-w-0 flex-1 flex-col gap-0.5">
                            <span class="flex min-w-0 items-baseline gap-2">
                              <span class="min-w-0 flex-1 truncate text-[13px] font-semibold" title={item.senderName}>{senderName(item.senderName)}</span>
                              <span class="shrink-0 text-sm text-[var(--color-text-2)] tabular-nums">
                                {(layout === 'drawer' || sort === 'time' ? clockFmt : stampFmt).format(item.createdAtMs)}
                              </span>
                            </span>
                            <span class="truncate text-sm text-[var(--color-text-2)]">
                              to {item.receiver}{layout === 'screen' || (item.machine !== localMachine && item.machine !== 'local') ? ` · ${machineName(item.machine)}` : ''}
                            </span>
                            <span class="pt-1">{@render preview(item)}</span>
                          </span>
                        </button>
                      </li>
                    {/each}
                  </ul>
                </Card.Root>
              {/each}
              {#if nextCursor}
                <Button class="w-full" size="sm" variant="ghost" disabled={loading} onclick={() => start('older', criteria())}>Load older</Button>
              {/if}
            </div>
          </ScrollArea>
        {/if}
      </div>
      {#if layout === 'screen'}
        <div class="min-h-0">
          {#if selected}
            <ScrollArea class="h-full"><div class="pb-1">{@render reader(selected)}</div></ScrollArea>
          {:else}
            <div class="flex h-full items-center justify-center rounded-xl bg-card">
              <EmptyState title="Select a message" body="Its full text, who sent it, and where it went appear here.">
                {#snippet icon()}<MessageSquare />{/snippet}
              </EmptyState>
            </div>
          {/if}
        </div>
      {:else if selected}
        <ScrollArea class="h-72 flex-none border-t border-border pt-2">{@render reader(selected)}</ScrollArea>
      {/if}
    </div>
  {/if}
</div>

<!--
  AgentTranscriptView.svelte — live-updating, chat-style sub-agent transcript inside the
  right-panel Agents -> Session drawer. Renders user prompt bubbles, collapsible tool-call
  activity groups, Markdown assistant replies, auto-scroll with a floating jump-to-bottom
  button, and live updates via `agents-childTranscript` (zero polling, zero Chat `rows/*`).
-->
<script lang="ts">
  import { tick, untrack } from 'svelte';
  import AlertCircle from '@lucide/svelte/icons/alert-circle';
  import ArrowDown from '@lucide/svelte/icons/arrow-down';
  import Check from '@lucide/svelte/icons/check';
  import Copy from '@lucide/svelte/icons/copy';

  import { isSocketAbort } from '@/shared/api';
  import { backendClockStore, createAbortScope, formatRelativeAge } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { IconButton } from '@/shared/ui/icon-button';
  import { MarkdownView } from '@/shared/ui/markdown-view';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    readChildAgentTranscript,
    subscribeChildTranscriptUpdates,
    type ChildTranscriptEntryDto,
    type ChildTranscriptSnapshotDto
  } from '../api/agentsSocket';
  import type { AgentActivityRow } from '../model/agentActivityModel';
  import {
    applyLiveTranscriptTail,
    groupAgentTranscriptEntries,
    mergeTranscriptEntries,
    retainShiftedOlderEntries
  } from '../model/agentTranscriptGroups';
  import AgentTranscriptToolGroup from './AgentTranscriptToolGroup.svelte';

  interface Props {
    visible: boolean;
    parentSessionId: string;
    row: AgentActivityRow;
    machine: string | null;
    attentionCount: number;
  }

  let { visible, parentSessionId, row, machine, attentionCount }: Props = $props();

  const BOTTOM_PIN_THRESHOLD_PX = 40;
  const PAGE_LIMIT = 200;

  let snapshot = $state<ChildTranscriptSnapshotDto | null>(null);
  let entries = $state<ChildTranscriptEntryDto[]>([]);
  let loading = $state(false);
  let loadingOlder = $state(false);
  let loadError = $state('');
  let pinnedToBottom = $state(true);
  let copiedSeq = $state<number | null>(null);
  let viewportEl = $state<HTMLElement | null>(null);

  const loadScope = createAbortScope();
  const olderScope = createAbortScope();
  let activeKey = '';
  let refreshInFlight = false;
  let refreshQueued = false;
  let refreshRunSeq = 0;
  let lastSeenRevision = '';
  let loadedAllOlder = false;
  let loadedOlderEntries: ChildTranscriptEntryDto[] = [];

  // Extract primitive derived values so reactive updates to unrelated `row` fields never
  // re-run the subscription/initial-load effect or cancel in-flight RPCs.
  const childId = $derived(row.childId);
  const targetMachine = $derived(row.machine ?? machine);
  const rowStatus = $derived(row.status);
  const rowActivity = $derived(row.activity ?? '');
  const rowLabel = $derived(row.label);
  const rowSeq = $derived(row.seq ?? 0);
  const rowUpdatedAtMs = $derived(row.updatedAtMs);
  const rowRevision = $derived(
    `${parentSessionId}:${childId}:${rowUpdatedAtMs}:${rowSeq}:${rowStatus}:${rowActivity}:${rowLabel}`
  );
  const items = $derived(groupAgentTranscriptEntries(entries));
  const hasOlder = $derived(Boolean(snapshot?.truncated && entries.length > 0 && snapshot.source === 'session_rows'));
  const isWorking = $derived(rowStatus === 'working');
  const lastEntrySeq = $derived(entries.length > 0 ? entries[entries.length - 1].seq : 0);
  const lastEntryLen = $derived(entries.length > 0 ? entries[entries.length - 1].text.length : 0);

  function handleScroll(): void {
    if (!viewportEl) return;
    const distanceFromBottom =
      viewportEl.scrollHeight - viewportEl.scrollTop - viewportEl.clientHeight;
    pinnedToBottom = distanceFromBottom <= BOTTOM_PIN_THRESHOLD_PX;
  }

  async function scrollToBottom(): Promise<void> {
    pinnedToBottom = true;
    await tick();
    if (viewportEl) {
      viewportEl.scrollTop = viewportEl.scrollHeight;
    }
  }

  async function copyPrompt(seq: number, text: string): Promise<void> {
    if (typeof navigator === 'undefined' || !navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(text);
      copiedSeq = seq;
    } catch {
      // Clipboard writes can be blocked in headless or unfocused windows.
    }
  }

  async function runRefresh(parentId: string, childId: string, childMachine: string | null): Promise<void> {
    const key = `${parentId}:${childId}:${childMachine ?? ''}`;
    if (refreshInFlight) {
      refreshQueued = true;
      return;
    }
    const runId = ++refreshRunSeq;
    refreshInFlight = true;
    try {
      do {
        refreshQueued = false;
        const signal = loadScope.next();
        if (!snapshot) loading = true;
        loadError = '';
        try {
          const next = await readChildAgentTranscript(
            { parentSessionId: parentId, childId, machine: childMachine, limit: PAGE_LIMIT },
            { signal, key: `agents:childTranscript:${parentId}:${childId}` }
          );
          if (signal.aborted || activeKey !== key) return;
          // When earlier history is already loaded, retain immutable entries that shifted off
          // the start of the latest live window so no gap opens between older pages and the tail.
          loadedOlderEntries = retainShiftedOlderEntries(loadedOlderEntries, entries, next.entries);
          entries = applyLiveTranscriptTail(loadedOlderEntries, next.entries);
          snapshot = loadedAllOlder ? { ...next, truncated: false } : next;
        } catch (cause) {
          if (signal.aborted || isSocketAbort(cause) || activeKey !== key) return;
          loadError = cause instanceof Error ? cause.message : String(cause);
        } finally {
          if (activeKey === key) loading = false;
        }
      } while (refreshQueued && activeKey === key);
    } finally {
      if (refreshRunSeq === runId) refreshInFlight = false;
    }
  }

  async function loadEarlierEntries(): Promise<void> {
    if (loadingOlder || !hasOlder || entries.length === 0) return;
    const oldestSeq = entries[0].seq;
    const key = activeKey;
    const parentId = parentSessionId;
    const activeChildId = childId;
    const childMachine = targetMachine;
    const previousHeight = viewportEl?.scrollHeight ?? 0;
    const previousTop = viewportEl?.scrollTop ?? 0;

    loadingOlder = true;
    const signal = olderScope.next();
    try {
      const older = await readChildAgentTranscript(
        {
          parentSessionId: parentId,
          childId: activeChildId,
          machine: childMachine,
          limit: PAGE_LIMIT,
          beforeSeq: oldestSeq
        },
        { signal, key: `agents:childTranscriptOlder:${parentId}:${activeChildId}` }
      );
      if (signal.aborted || activeKey !== key) return;
      loadedOlderEntries = mergeTranscriptEntries(older.entries, loadedOlderEntries);
      entries = mergeTranscriptEntries(older.entries, entries);
      if (!older.truncated || older.entries.length === 0) {
        loadedAllOlder = true;
      }
      if (snapshot) {
        snapshot = {
          ...snapshot,
          totalEntries: Math.max(snapshot.totalEntries, older.totalEntries),
          truncated: loadedAllOlder ? false : older.truncated
        };
      }
      await tick();
      if (viewportEl && previousHeight > 0) {
        viewportEl.scrollTop = previousTop + (viewportEl.scrollHeight - previousHeight);
      }
    } catch (cause) {
      if (signal.aborted || isSocketAbort(cause) || activeKey !== key) return;
      loadError = cause instanceof Error ? cause.message : String(cause);
    } finally {
      if (activeKey === key) loadingOlder = false;
    }
  }

  // Initial load + push subscription lifecycle (tracks ONLY primitive identity values so
  // status/activity updates on `row` never tear down the subscription or abort in-flight loads).
  $effect(() => {
    if (!visible) return;
    const parentId = parentSessionId;
    const activeChildId = childId;
    const childMachine = targetMachine;
    const key = `${parentId}:${activeChildId}:${childMachine ?? ''}`;

    return untrack(() => {
      activeKey = key;
      snapshot = null;
      entries = [];
      loadError = '';
      loading = true;
      loadingOlder = false;
      pinnedToBottom = true;
      copiedSeq = null;
      refreshInFlight = false;
      refreshQueued = false;
      lastSeenRevision = '';
      loadedAllOlder = false;
      loadedOlderEntries = [];

      void runRefresh(parentId, activeChildId, childMachine);
      const unsubscribe = subscribeChildTranscriptUpdates(
        activeChildId,
        () => {
          if (activeKey === key) {
            void runRefresh(parentId, activeChildId, childMachine);
          }
        },
        childMachine
      );

      return () => {
        unsubscribe();
        loadScope.next();
        olderScope.next();
        if (activeKey === key) activeKey = '';
      };
    });
  });

  // Refresh cleanly in place whenever primitive row metadata transitions (status, activity, seq, timestamp).
  $effect(() => {
    if (!visible) {
      untrack(() => {
        lastSeenRevision = '';
      });
      return;
    }
    const rev = rowRevision;
    const parentId = parentSessionId;
    const activeChildId = childId;
    const childMachine = targetMachine;
    untrack(() => {
      if (!lastSeenRevision || !lastSeenRevision.startsWith(`${parentId}:${activeChildId}:`)) {
        lastSeenRevision = rev;
        return;
      }
      if (rev !== lastSeenRevision) {
        lastSeenRevision = rev;
        void runRefresh(parentId, activeChildId, childMachine);
      }
    });
  });

  // Auto-scroll to bottom when new items arrive while pinned at the bottom.
  $effect(() => {
    void entries.length;
    void lastEntrySeq;
    void lastEntryLen;
    if (!visible || !pinnedToBottom || !viewportEl) return;
    untrack(() => {
      void scrollToBottom();
    });
  });

  $effect(() => {
    const el = viewportEl;
    if (!el) return;
    el.addEventListener('scroll', handleScroll, { passive: true });
    return () => el.removeEventListener('scroll', handleScroll);
  });

  $effect(() =>
    untrack(() => {
      return () => {
        loadScope.dispose();
        olderScope.dispose();
      };
    })
  );
</script>

<div class="transcript-shell" data-testid="agent-transcript-view">
  {#if row.activity || attentionCount > 0}
    <div class="meta-strip">
      {#if row.activity}
        <span class="meta-text" title={row.activity}>{row.activity}</span>
      {/if}
      {#if attentionCount > 0}
        <Chip tone="attention">
          {attentionCount} {attentionCount === 1 ? 'needs you' : 'need you'}
        </Chip>
      {/if}
    </div>
  {/if}

  {#if loadError}
    <div class="error-strip" role="alert">
      <AlertCircle size={13} aria-hidden="true" />
      <span>{loadError}</span>
    </div>
  {/if}

  <div class="scroll-host">
    <ScrollArea class="h-full min-h-0 min-w-0 w-full flex-1" bind:viewportRef={viewportEl}>
      <div class="timeline" data-testid="agent-transcript-preview">
        {#if hasOlder}
          <div class="load-older">
            <Button
              size="sm"
              variant="ghost"
              disabled={loadingOlder}
              onclick={() => void loadEarlierEntries()}
            >
              {loadingOlder
                ? 'Loading earlier…'
                : `Load earlier (${entries.length} of ${snapshot?.totalEntries ?? entries.length})`}
            </Button>
          </div>
        {:else if snapshot?.truncated}
          <p class="truncated-note">
            Showing latest {entries.length} of {snapshot.totalEntries} entries.
          </p>
        {/if}

        {#if loading && items.length === 0}
          <div class="empty-state">
            <WorkingSpinner size={14} />
            <span>Loading sub-agent transcript…</span>
          </div>
        {:else if items.length === 0}
          <div class="empty-state">
            <span>No transcript activity recorded for this sub-agent yet.</span>
          </div>
        {:else}
          {#each items as item (item.key)}
            {#if item.kind === 'user'}
              <article class="prompt-bubble" data-testid="agent-transcript-user">
                <div class="prompt-header">
                  <span class="prompt-label">Prompt</span>
                  {#if item.createdAtMs > 0}
                    <span class="timestamp">
                      {formatRelativeAge(item.createdAtMs, backendClockStore.nowMs)}
                    </span>
                  {/if}
                  <IconButton
                    label={copiedSeq === item.seq ? 'Copied prompt' : 'Copy prompt'}
                    size="xs"
                    variant="ghost"
                    onclick={() => void copyPrompt(item.seq, item.text)}
                  >
                    {#if copiedSeq === item.seq}
                      <Check size={12} aria-hidden="true" />
                    {:else}
                      <Copy size={12} aria-hidden="true" />
                    {/if}
                  </IconButton>
                </div>
                <p class="prompt-body">{item.text}</p>
              </article>
            {:else if item.kind === 'tool-group'}
              <AgentTranscriptToolGroup group={item} />
            {:else if item.kind === 'assistant'}
              <article class="assistant-turn" data-testid="agent-transcript-assistant">
                <MarkdownView text={item.text} />
              </article>
            {:else if item.kind === 'error'}
              <div class="error-banner" role="alert" data-testid="agent-transcript-error">
                <AlertCircle size={14} aria-hidden="true" />
                <p>{item.text}</p>
              </div>
            {:else if item.kind === 'status'}
              <div class="status-note">
                {#if item.state}
                  <Chip tone="neutral">{item.state}</Chip>
                {/if}
                <span>{item.text}</span>
              </div>
            {/if}
          {/each}

          {#if isWorking}
            <div class="working-footer">
              <WorkingSpinner size={12} />
              <span>Working…</span>
            </div>
          {/if}
        {/if}
      </div>
    </ScrollArea>

    {#if !pinnedToBottom}
      <button
        type="button"
        class="jump-bottom-btn"
        aria-label="Scroll to latest"
        title="Scroll to latest"
        data-testid="agent-transcript-scroll-bottom"
        onclick={() => void scrollToBottom()}
      >
        <ArrowDown size={14} aria-hidden="true" />
      </button>
    {/if}
  </div>
</div>

<style>
  .transcript-shell { display: flex; flex-direction: column; flex: 1; min-height: 0; min-width: 0; width: 100%; max-width: 100%; }
  .meta-strip { display: flex; align-items: center; gap: 8px; padding: 0 10px 8px; border-bottom: 1px solid var(--color-border); font-size: 11.5px; color: var(--color-text-3); min-width: 0; }
  .meta-text { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .error-strip { display: flex; align-items: center; gap: 6px; padding: 6px 10px; font-size: 12px; color: var(--color-bad); border-bottom: 1px solid var(--color-border); min-width: 0; }
  .scroll-host { position: relative; display: flex; flex: 1; min-height: 0; min-width: 0; width: 100%; max-width: 100%; overflow: hidden; }
  .scroll-host :global([data-slot="scroll-area"]) { width: 100%; min-width: 0; max-width: 100%; }
  .scroll-host :global([data-scroll-area-viewport]) { width: 100%; min-width: 0; max-width: 100%; }
  .scroll-host :global([data-scroll-area-content]) { width: 100%; min-width: 0; max-width: 100%; }
  .timeline { display: flex; flex-direction: column; gap: 10px; padding: 10px 10px 24px; width: 100%; min-width: 0; max-width: 100%; box-sizing: border-box; }
  .load-older { display: flex; justify-content: center; }
  .truncated-note { margin: 0; text-align: center; font-size: 11.5px; color: var(--color-text-3); }
  .empty-state { display: flex; align-items: center; justify-content: center; gap: 8px; padding: 28px 12px; font-size: 12.5px; color: var(--color-text-3); text-align: center; }
  .prompt-bubble { display: flex; flex-direction: column; gap: 4px; padding: 8px 10px; border-radius: 12px; border: 1px solid var(--color-border); background: var(--color-elevated); min-width: 0; max-width: 100%; box-sizing: border-box; }
  .prompt-header { display: flex; align-items: center; gap: 6px; font-size: 11px; color: var(--color-text-3); min-width: 0; }
  .prompt-label { font-weight: 600; color: var(--color-text-2); }
  .timestamp { margin-left: auto; font-variant-numeric: tabular-nums; }
  .prompt-body { margin: 0; font-size: 13px; line-height: 1.45; color: var(--color-text); white-space: pre-wrap; overflow-wrap: anywhere; }
  .assistant-turn { padding: 2px; min-width: 0; max-width: 100%; overflow: hidden; box-sizing: border-box; }
  .error-banner { display: flex; align-items: flex-start; gap: 8px; padding: 8px 10px; border-radius: 8px; border: 1px solid color-mix(in srgb, var(--color-bad) 35%, transparent); background: color-mix(in srgb, var(--color-bad) 10%, transparent); color: var(--color-bad); font-size: 12.5px; line-height: 1.45; min-width: 0; max-width: 100%; box-sizing: border-box; }
  .error-banner p { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; min-width: 0; }
  .status-note { display: flex; align-items: center; gap: 8px; padding: 6px 8px; border-radius: 8px; background: var(--color-elevated); font-size: 12px; color: var(--color-text-2); min-width: 0; max-width: 100%; box-sizing: border-box; overflow-wrap: anywhere; }
  .working-footer { display: flex; align-items: center; gap: 6px; padding: 2px 4px; font-size: 12px; color: var(--color-text-3); }
  .jump-bottom-btn { position: absolute; right: 14px; bottom: 14px; z-index: 10; display: inline-flex; align-items: center; justify-content: center; width: 30px; height: 30px; border-radius: 999px; border: 1px solid var(--color-border); background: var(--color-elevated); color: var(--color-text); box-shadow: 0 4px 12px rgba(0, 0, 0, 0.35); cursor: pointer; }
  .jump-bottom-btn:hover { background: var(--color-hover); }
</style>

<!--
  AgentsPage.svelte — Right-panel Agents tab with Session, Workflows, Messages, and Inbox subviews.
  Composes Workflows & Inbox via Strategy C snippet props from app/layout/WorkbenchRightPanel.
  Helper transcripts open directly in native GPUIKit Chat (web/ never touches Chat rows/*).
-->
<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import Bot from '@lucide/svelte/icons/bot';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import Workflow from '@lucide/svelte/icons/workflow';

  import {
    childrenOfSession,
    needsForSession,
    sessionDirectoryStore,
    sessionSelectionStore,
    type SessionSummary
  } from '@/entities/session';
  import {
    AgentMailList,
    countAgentMailUnread,
    createAgentMailUnreadTracker
  } from '@/features/agent-mail';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import {
    backendClockStore,
    createAbortScope,
    formatRelativeAge,
    parseRemoteWorkspacePath
  } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import * as Card from '@/shared/ui/card';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import {
    readChildAgentTranscript,
    type ChildTranscriptSnapshotDto
  } from '../api/agentsSocket';
  import {
    AGENT_STATUS_TONE,
    AGENT_STATUS_WORD,
    agentActivityRowsFromSources
  } from '../model/agentActivityModel';
  import AgentRow from './AgentRow.svelte';

  interface WorkflowsTabContext {
    visible: boolean;
    root: string;
    machine: string | null;
    onShowRunMessages: (runId: string, label: string, runMachine?: string | null) => void;
  }

  interface InboxTabContext {
    visible: boolean;
    sessions: SessionSummary[];
    onStepCountChange: (count: number) => void;
  }

  interface Props {
    visible: boolean;
    inboxWaitingStepCount: number;
    onShowRunMessages: (runId: string, label: string, runMachine?: string | null) => void;
    onOpenWorkflows: () => void;
    workflowsTab: Snippet<[WorkflowsTabContext]>;
    inboxTab: Snippet<[InboxTabContext]>;
  }

  let {
    visible,
    inboxWaitingStepCount,
    onShowRunMessages,
    onOpenWorkflows,
    workflowsTab,
    inboxTab
  }: Props = $props();

  let view = $state<'session' | 'workflows' | 'messages' | 'inbox'>('session');
  let selectedChildId = $state<string | null>(null);
  let inboxStepCountOverride = $state<number | null>(null);
  let detailError = $state('');
  let transcript = $state<ChildTranscriptSnapshotDto | null>(null);
  let transcriptLoading = $state(false);
  const transcriptScope = createAbortScope();

  const localMachine = $derived(socketConnectionStore.localEngineMachine);
  const selectedSession = $derived(sessionSelectionStore.selected);
  const ownedId = $derived(sessionSelectionStore.selectedId);
  const root = $derived(selectedSession?.checkoutRoot ?? selectedSession?.root ?? '');
  const remoteRoot = $derived(parseRemoteWorkspacePath(root));
  const machine = $derived(selectedSession?.machine ?? remoteRoot?.machine ?? null);
  const workflowRoot = $derived(remoteRoot?.path ?? root);
  const resolvedSessionMachine = $derived(machine || localMachine || 'local');

  const unreadTracker = createAgentMailUnreadTracker(async (sessionRef, seenCuts, signal) => {
    return await countAgentMailUnread({ session: sessionRef, seenCuts }, { signal });
  });

  // Watch Engine `sessions` stream while the Agents panel is open so live subagents stay current.
  $effect(() => {
    if (!visible || !localMachine) return;
    const targetMachine = localMachine;
    return untrack(() => {
      const stopSessions = engineStreamStore.watchScope({ machine: targetMachine, topic: 'sessions', key: null });
      return () => {
        stopSessions();
      };
    });
  });

  // Track unread Agent Mail for the active session.
  $effect(() => {
    const id = ownedId;
    const mach = resolvedSessionMachine;
    untrack(() => {
      selectedChildId = null;
      detailError = '';
      transcript = null;
      transcriptLoading = false;
      transcriptScope.next();
      unreadTracker.select(id && mach ? { machine: mach, id } : null);
    });
  });

  $effect(() =>
    untrack(() => {
      return () => {
        unreadTracker.dispose();
        transcriptScope.dispose();
      };
    })
  );

  let lastMailRev = -1;
  $effect(() => {
    if (!visible || view === 'messages') return;
    const rev = engineStreamStore.revision;
    untrack(() => {
      if (lastMailRev === -1) {
        lastMailRev = rev;
        return;
      }
      if (rev !== lastMailRev) {
        lastMailRev = rev;
        unreadTracker.changed();
      }
    });
  });

  const openNeedSessionIds = $derived(
    new Set(
      engineStreamStore
        .topicItems('needs_me')
        .filter((item) => item.value.state === 'open' && typeof item.value.sessionId === 'string')
        .map((item) => item.value.sessionId as string)
    )
  );

  const waitingSessions = $derived(
    sessionDirectoryStore.list.filter((session) => {
      if (openNeedSessionIds.has(session.id)) return true;
      const st = (session.status ?? '').toLowerCase();
      return st === 'waiting-approval' || st === 'waiting-input' || st === 'needs_me' || st === 'waiting';
    })
  );

  $effect(() => {
    if (!visible || view !== 'inbox') {
      untrack(() => {
        inboxStepCountOverride = null;
      });
    }
  });

  const inboxStepCount = $derived(
    visible && view === 'inbox' && inboxStepCountOverride !== null
      ? inboxStepCountOverride
      : inboxWaitingStepCount
  );
  const inboxCount = $derived(inboxStepCount + waitingSessions.length);

  const VIEW_OPTIONS = $derived([
    { value: 'session', label: 'Session' },
    { value: 'workflows', label: 'Workflows' },
    { value: 'messages', label: unreadTracker.unread > 0 ? `Messages ${unreadTracker.unread}` : 'Messages' },
    { value: 'inbox', label: inboxCount > 0 ? `Inbox ${inboxCount}` : 'Inbox' }
  ]);

  const engineChildren = $derived(
    ownedId && resolvedSessionMachine
      ? childrenOfSession({ machine: resolvedSessionMachine, id: ownedId })
      : []
  );

  const rows = $derived(
    ownedId
      ? agentActivityRowsFromSources({
          parentSessionId: ownedId,
          sessions: sessionDirectoryStore.list,
          engineChildren,
          waitingSessionIds: openNeedSessionIds,
          localMachine
        })
      : []
  );

  const selectedRow = $derived(rows.find((row) => row.childId === selectedChildId) ?? null);
  const selectedChildNeeds = $derived(
    selectedRow
      ? needsForSession({ machine: selectedRow.machine ?? resolvedSessionMachine, id: selectedRow.childId })
      : []
  );

  $effect(() => {
    const isShown = visible && view === 'session';
    const parentId = ownedId;
    const row = selectedRow;
    if (!isShown || !parentId || !row) {
      untrack(() => {
        transcriptScope.next();
        transcript = null;
        transcriptLoading = false;
      });
      return;
    }
    const childId = row.childId;
    const childMachine = row.machine ?? machine;
    untrack(() => {
      void loadChildTranscript(parentId, childId, childMachine);
    });
  });

  function openHelperChat(childId: string, childMachine: string | null, title: string): void {
    detailError = '';
    workbenchNavigationStore.jumpToSession({ id: childId, machine: childMachine, title });
  }

  async function loadChildTranscript(
    parentSessionId: string,
    childId: string,
    childMachine: string | null
  ): Promise<void> {
    const signal = transcriptScope.next();
    detailError = '';
    transcriptLoading = true;
    try {
      const snapshot = await readChildAgentTranscript(
        { parentSessionId, childId, machine: childMachine, limit: 40 },
        { signal, key: `agents:childTranscript:${parentSessionId}:${childId}` }
      );
      if (signal.aborted || ownedId !== parentSessionId || selectedChildId !== childId) return;
      transcript = snapshot;
    } catch (cause) {
      if (signal.aborted || isSocketAbort(cause)) return;
      detailError = cause instanceof Error ? cause.message : String(cause);
    } finally {
      if (!signal.aborted && ownedId === parentSessionId && selectedChildId === childId) {
        transcriptLoading = false;
      }
    }
  }

  function transcriptRoleLabel(role: string, toolName: string | null | undefined = null): string {
    if (role === 'tool') return toolName ? `Tool · ${toolName}` : 'Tool';
    if (role === 'user') return 'Prompt';
    if (role === 'assistant') return 'Agent';
    if (role === 'system') return 'System';
    return role || 'Entry';
  }
</script>

<section class="agents-panel flex h-full min-h-0 flex-col" data-testid="agents-panel">
  <PanelHeader title="Agents" count={view === 'session' && rows.length > 0 ? rows.length : null} />
  <div class="px-2 pb-2">
    <SegmentedControl
      items={VIEW_OPTIONS}
      value={view}
      size="sm"
      aria-label="Agent view"
      class="w-full"
      onValueChange={(value) => (view = value as typeof view)}
    />
  </div>

  {#if view === 'workflows'}
    <div class="px-2 pb-2">
      <Button size="sm" class="w-full" onclick={onOpenWorkflows}><Workflow />Open Workflows</Button>
    </div>
    {@render workflowsTab({ visible, root: workflowRoot, machine, onShowRunMessages })}
  {:else if view === 'messages'}
    <AgentMailList
      visible={visible && view === 'messages'}
      layout="drawer"
      session={ownedId}
      sessionMachine={resolvedSessionMachine}
      onShowRun={onShowRunMessages}
      onSeen={(cut) => unreadTracker.seen(cut)}
    />
  {:else if view === 'inbox'}
    {@render inboxTab({
      visible: visible && view === 'inbox',
      sessions: waitingSessions,
      onStepCountChange: (count) => {
        if (visible && view === 'inbox') inboxStepCountOverride = count;
      }
    })}
  {:else if visible && selectedRow && ownedId}
    <div class="flex min-w-0 items-center gap-2 px-2 pb-2" data-testid="agent-transcript-header">
      <Button variant="ghost" size="sm" iconPosition="start" onclick={() => { selectedChildId = null; detailError = ''; }}>
        <ArrowLeft data-icon="inline-start" />Back
      </Button>
      <span class="min-w-0 flex-1 truncate">{selectedRow.label}</span>
      <Chip tone={AGENT_STATUS_TONE[selectedRow.status]}>{AGENT_STATUS_WORD[selectedRow.status]}</Chip>
      {#if selectedRow.isHelper}
        <Button
          variant="ghost"
          size="sm"
          iconPosition="start"
          onclick={() => openHelperChat(selectedRow.childId, selectedRow.machine, selectedRow.label)}
        >
          <MessageSquare data-icon="inline-start" />Open chat
        </Button>
      {/if}
    </div>
    {#if detailError}
      <p role="alert" class="px-3 pb-2 text-sm text-destructive">{detailError}</p>
    {/if}
    <ScrollArea class="min-h-0 flex-1">
      <div class="flex flex-col gap-2 px-2 pb-3">
        <Card.Root size="sm" class="gap-2 bg-foreground/8">
          <Card.Content class="flex flex-col gap-2 text-[13px]">
            {#if selectedRow.activity}
              <p class="text-muted-foreground">{selectedRow.activity}</p>
            {/if}
            <dl class="flex flex-col">
              {#if selectedRow.provider}
                <div class="flex min-h-7 items-center gap-3 border-b py-1">
                  <dt class="w-20 shrink-0 text-sm text-muted-foreground">Provider</dt>
                  <dd class="min-w-0 flex-1 text-right">{selectedRow.provider}</dd>
                </div>
              {/if}
              {#if selectedRow.branch}
                <div class="flex min-h-7 items-center gap-3 border-b py-1">
                  <dt class="w-20 shrink-0 text-sm text-muted-foreground">Branch</dt>
                  <dd class="min-w-0 flex-1 truncate text-right font-mono text-xs">{selectedRow.branch}</dd>
                </div>
              {/if}
              {#if selectedRow.updatedAtMs > 0}
                <div class="flex min-h-7 items-center gap-3 py-1">
                  <dt class="w-20 shrink-0 text-sm text-muted-foreground">Updated</dt>
                  <dd class="min-w-0 flex-1 text-right tabular-nums">{formatRelativeAge(selectedRow.updatedAtMs, backendClockStore.nowMs)}</dd>
                </div>
              {/if}
            </dl>
            {#if selectedChildNeeds.length > 0}
              <p class="rounded-md bg-(--color-attention-bg) px-2.5 py-1.5 text-xs text-(--color-attention)">
                {selectedChildNeeds.length} {selectedChildNeeds.length === 1 ? 'item needs' : 'items need'} your attention in this helper session.
              </p>
            {/if}
            <div class="flex flex-wrap gap-2 pt-1">
              {#if selectedRow.isHelper}
                <Button size="sm" onclick={() => openHelperChat(selectedRow.childId, selectedRow.machine, selectedRow.label)}>
                  <MessageSquare />Open transcript in Chat
                </Button>
              {/if}
              <Button
                size="sm"
                variant="secondary"
                disabled={transcriptLoading}
                onclick={() => void loadChildTranscript(ownedId, selectedRow.childId, selectedRow.machine ?? machine)}
              >
                {transcriptLoading ? 'Loading preview…' : 'Refresh preview'}
              </Button>
            </div>
          </Card.Content>
        </Card.Root>

        <Card.Root size="sm" class="gap-2 bg-foreground/8" data-testid="agent-transcript-preview">
          <Card.Header>
            <div class="flex min-w-0 items-center gap-2">
              <h3 class="min-w-0 flex-1 truncate text-[13px] leading-tight font-semibold text-foreground">
                Transcript preview
              </h3>
              {#if transcript && transcript.entries.length > 0}
                <Chip tone="count">{transcript.entries.length}</Chip>
              {/if}
            </div>
          </Card.Header>
          <Card.Content class="flex flex-col gap-2 text-[13px]">
            {#if transcriptLoading && !transcript}
              <p class="text-sm text-muted-foreground">Reading bounded child transcript…</p>
            {:else if !transcript || transcript.entries.length === 0}
              <p class="text-sm text-muted-foreground">No transcript entries recorded for this sub-agent yet.</p>
            {:else}
              {#if transcript.truncated}
                <p class="text-xs text-muted-foreground">
                  Showing latest {transcript.entries.length} of {transcript.totalEntries} entries.
                </p>
              {/if}
              <ol class="m-0 flex list-none flex-col gap-2 p-0">
                {#each transcript.entries as entry (entry.seq)}
                  <li class="flex min-w-0 flex-col gap-1 rounded-md bg-background/60 px-2.5 py-2">
                    <div class="flex min-w-0 items-center gap-2">
                      <Chip tone={entry.role === 'tool' ? 'neutral' : entry.role === 'user' ? 'live' : 'good'}>
                        {transcriptRoleLabel(entry.role, entry.toolName)}
                      </Chip>
                      {#if entry.toolState}
                        <span class="truncate text-xs text-muted-foreground">{entry.toolState}</span>
                      {/if}
                      {#if entry.createdAtMs > 0}
                        <span class="ml-auto shrink-0 text-xs text-muted-foreground tabular-nums">
                          {formatRelativeAge(entry.createdAtMs, backendClockStore.nowMs)}
                        </span>
                      {/if}
                    </div>
                    {#if entry.text}
                      <p class="leading-snug whitespace-pre-wrap [overflow-wrap:anywhere]">{entry.text}</p>
                    {/if}
                  </li>
                {/each}
              </ol>
            {/if}
          </Card.Content>
        </Card.Root>
      </div>
    </ScrollArea>
  {:else if rows.length === 0}
    <EmptyState
      title="No session agents yet"
      body="When this thread starts helper sessions or sub-agents, or runs a workflow, they show up here with live status, activity, and token usage."
      data-testid="agents-panel-empty"
    >
      {#snippet icon()}<Bot />{/snippet}
    </EmptyState>
  {:else}
    <ScrollArea class="min-h-0 flex-1">
      <ul class="flex flex-col gap-1 p-2">
        {#each rows as row (row.childId)}
          <li class="min-w-0">
            <AgentRow {row} selected={false} onselect={(id) => (selectedChildId = id)} />
          </li>
        {/each}
      </ul>
    </ScrollArea>
  {/if}
</section>

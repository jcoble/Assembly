<!--
  AgentsPage.svelte — Right-panel Agents tab with Session, Workflows, Messages, and Inbox subviews.
  Composes Workflows & Inbox via Strategy C snippet props from app/layout/WorkbenchRightPanel.
  Sub-agent transcripts stream live via `agents/readChildTranscript` + `agents-childTranscript`
  (web/ never touches Chat `rows/*`) and can jump directly into native GPUIKit Chat via Open chat.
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
  import { createAbortScope, parseRemoteWorkspacePath } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import {
    listSessionSubagents,
    subscribeSessionSubagents,
    type SessionSubagentDto
  } from '../api/agentsSocket';
  import {
    AGENT_STATUS_TONE,
    AGENT_STATUS_WORD,
    agentActivityRowsFromSources
  } from '../model/agentActivityModel';
  import AgentRow from './AgentRow.svelte';
  import AgentTranscriptView from './AgentTranscriptView.svelte';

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
  let nativeSubagents = $state<SessionSubagentDto[]>([]);

  const subagentsScope = createAbortScope();
  let activeSubagentsKey = '';
  let lastLoadedSubagentsKey = '';
  let subagentsInFlight = false;
  let subagentsQueued = false;
  let subagentsRunSeq = 0;

  async function refreshNativeSubagents(parentId: string, parentMachine: string | null): Promise<void> {
    const key = `${parentId}:${parentMachine ?? ''}`;
    if (subagentsInFlight) {
      subagentsQueued = true;
      return;
    }
    const runId = ++subagentsRunSeq;
    subagentsInFlight = true;
    try {
      do {
        subagentsQueued = false;
        const signal = subagentsScope.next();
        try {
          const result = await listSessionSubagents(
            { parentSessionId: parentId, machine: parentMachine },
            { signal, key: `agents:listSubagents:${parentId}` }
          );
          if (signal.aborted || activeSubagentsKey !== key) return;
          nativeSubagents = Array.isArray(result.subagents) ? result.subagents : [];
        } catch (cause) {
          if (signal.aborted || isSocketAbort(cause) || activeSubagentsKey !== key) return;
        }
      } while (subagentsQueued && activeSubagentsKey === key);
    } finally {
      if (subagentsRunSeq === runId) subagentsInFlight = false;
    }
  }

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

  // Track unread Agent Mail for the active session and reset child selection on session switch.
  $effect(() => {
    const id = ownedId;
    const mach = resolvedSessionMachine;
    untrack(() => {
      selectedChildId = null;
      unreadTracker.select(id && mach ? { machine: mach, id } : null);
    });
  });

  $effect(() =>
    untrack(() => {
      return () => {
        unreadTracker.dispose();
        subagentsScope.dispose();
      };
    })
  );

  // Load and live-subscribe to provider-native sub-agents for the active parent session (local & remote).
  $effect(() => {
    if (!visible || view !== 'session' || !ownedId) {
      untrack(() => {
        activeSubagentsKey = '';
        subagentsScope.next();
      });
      return;
    }
    const parentId = ownedId;
    const parentMachine = machine;
    const key = `${parentId}:${parentMachine ?? ''}`;
    return untrack(() => {
      if (lastLoadedSubagentsKey !== key) {
        nativeSubagents = [];
        lastLoadedSubagentsKey = key;
      }
      activeSubagentsKey = key;
      subagentsInFlight = false;
      subagentsQueued = false;
      void refreshNativeSubagents(parentId, parentMachine);
      const unsubscribe = subscribeSessionSubagents(
        parentId,
        () => {
          if (activeSubagentsKey === key) {
            void refreshNativeSubagents(parentId, parentMachine);
          }
        },
        parentMachine
      );
      return () => {
        unsubscribe();
        subagentsScope.next();
        if (activeSubagentsKey === key) activeSubagentsKey = '';
      };
    });
  });

  // Safety refresh when the parent session's status/timestamp changes while viewing Session agents.
  let lastParentMetaRev = '';
  $effect(() => {
    if (!visible || view !== 'session' || !ownedId) {
      untrack(() => {
        lastParentMetaRev = '';
      });
      return;
    }
    const parentId = ownedId;
    const parentMachine = machine;
    const rev = `${parentId}:${selectedSession?.status ?? ''}:${selectedSession?.updatedAt ?? ''}`;
    untrack(() => {
      if (!lastParentMetaRev || !lastParentMetaRev.startsWith(`${parentId}:`)) {
        lastParentMetaRev = rev;
        return;
      }
      if (rev !== lastParentMetaRev) {
        lastParentMetaRev = rev;
        void refreshNativeSubagents(parentId, parentMachine);
      }
    });
  });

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
          nativeSubagents,
          parentMachine: machine,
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

  // Also watch remote Engine `sessions` streams for the parent's machine and any selected remote child.
  $effect(() => {
    if (!visible) return;
    const remotes = new Set<string>();
    for (const candidate of [machine, selectedRow?.machine ?? null]) {
      if (candidate && candidate !== 'local' && candidate !== localMachine) {
        remotes.add(candidate);
      }
    }
    if (remotes.size === 0) return;
    return untrack(() => {
      const stops = [...remotes].map((targetMachine) =>
        engineStreamStore.watchScope({ machine: targetMachine, topic: 'sessions', key: null })
      );
      return () => {
        for (const stop of stops) stop();
      };
    });
  });

  function openHelperChat(childId: string, childMachine: string | null, title: string): void {
    workbenchNavigationStore.jumpToSession({ id: childId, machine: childMachine, title });
  }
</script>

<section class="agents-panel flex h-full min-h-0 min-w-0 w-full flex-col" data-testid="agents-panel">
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
    <div class="flex min-w-0 items-center gap-1.5 px-2 pb-1.5" data-testid="agent-transcript-header">
      <Button variant="ghost" size="sm" iconPosition="start" class="px-1.5" onclick={() => { selectedChildId = null; }}>
        <ArrowLeft data-icon="inline-start" />Back
      </Button>
      <span class="min-w-0 flex-1 truncate text-[13px] font-medium" title={selectedRow.label}>{selectedRow.label}</span>
      <Chip tone={AGENT_STATUS_TONE[selectedRow.status]}>{AGENT_STATUS_WORD[selectedRow.status]}</Chip>
      {#if selectedRow.isHelper}
        <Button
          variant="ghost"
          size="sm"
          iconPosition="start"
          class="px-1.5"
          onclick={() => openHelperChat(selectedRow.childId, selectedRow.machine, selectedRow.label)}
        >
          <MessageSquare data-icon="inline-start" />Open chat
        </Button>
      {/if}
    </div>
    <AgentTranscriptView
      visible={visible && view === 'session'}
      parentSessionId={ownedId}
      row={selectedRow}
      {machine}
      attentionCount={selectedChildNeeds.length}
    />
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

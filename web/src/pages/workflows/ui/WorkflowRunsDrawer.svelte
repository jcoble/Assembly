<!-- Agents > Workflows drawer: list, compose, control, step details & timeline for workflow runs. -->
<script lang="ts">
  import { untrack } from 'svelte';
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import Check from '@lucide/svelte/icons/check';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Circle from '@lucide/svelte/icons/circle';
  import CircleAlert from '@lucide/svelte/icons/circle-alert';
  import CircleCheck from '@lucide/svelte/icons/circle-check';
  import CircleDashed from '@lucide/svelte/icons/circle-dashed';
  import CircleDot from '@lucide/svelte/icons/circle-dot';
  import CircleMinus from '@lucide/svelte/icons/circle-minus';
  import CircleStop from '@lucide/svelte/icons/circle-stop';
  import CircleX from '@lucide/svelte/icons/circle-x';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import MessagesSquare from '@lucide/svelte/icons/messages-square';
  import Pause from '@lucide/svelte/icons/pause';
  import Play from '@lucide/svelte/icons/play';
  import Plus from '@lucide/svelte/icons/plus';
  import RotateCcw from '@lucide/svelte/icons/rotate-ccw';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';

  import { projectDirectoryStore } from '@/entities/project';
  import { sessionSelectionStore } from '@/entities/session';
  import { listAgentMailPage } from '@/features/agent-mail';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { backendClockStore, createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import * as Card from '@/shared/ui/card';
  import { Chip } from '@/shared/ui/chip';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    answerWorkflowPause,
    approveWorkflowGate,
    cancelWorkflowRun,
    createWorkflowRun,
    listWorkflowDefinitionPaths,
    listWorkflowRunHistory,
    listWorkflowRuns,
    pauseWorkflowRun,
    resumeWorkflowRun,
    retryWorkflowNode,
    startWorkflowRun
  } from '../api/workflowEngineClient';
  import { supportedWorkflowWaitingActions } from '../model/workflowEngineMapper';
  import {
    workflowErrorText,
    type WorkflowNodeRunRecord,
    type WorkflowRunRecord
  } from '../model/workflowRecords';
  import {
    orderWorkflowNodes,
    workflowNodeElapsed,
    workflowRunTitle,
    workflowRunTone,
    workflowStepMeta,
    workflowStepStatus,
    workflowStepTitle,
    workflowStoppedLine
  } from '../model/workflowRunsPresentation';
  import {
    applyWorkflowRunSnapshots,
    beginWorkflowRunsLoad,
    failWorkflowRunsLoad,
    filteredWorkflowRunRecords,
    resetWorkflowRunsStore,
    selectedWorkflowRunRecord,
    selectWorkflowRunId,
    upsertWorkflowRunSnapshot,
    workflowRunsState
  } from '../model/workflowRunsStore.svelte';
  import { buildWorkflowTimeline, type WorkflowTimelineItem } from '../model/workflowTimelineProjection';
  import WorkflowPipelineStrip from './WorkflowPipelineStrip.svelte';
  import WorkflowRunComposeForm from './WorkflowRunComposeForm.svelte';
  import WorkflowStepDetails, { type WorkflowStepStatus } from './WorkflowStepDetails.svelte';
  import WorkflowTimeline from './WorkflowTimeline.svelte';

  interface Props {
    visible: boolean;
    root: string;
    machine: string | null;
    onShowMessages: (runId: string, label: string, runMachine?: string | null) => void;
  }

  let { visible, root, machine, onShowMessages }: Props = $props();

  let composing = $state(false);
  let taskKey = $state('');
  let taskTitle = $state('');
  let taskBody = $state('');
  let workflowFiles = $state<string[]>([]);
  let workflowPath = $state('');
  let busy = $state<string | null>(null);
  let loadGeneration = 0;
  let openStepId = $state<string | null>(null);
  let timeline = $state<{ runId: string; items: WorkflowTimelineItem[]; error: string; loading: boolean } | null>(null);

  const loadScope = createAbortScope();
  const actionScope = createAbortScope();
  const timelineScope = createAbortScope();

  const now = $derived(backendClockStore.nowMs);
  const localMachine = $derived(socketConnectionStore.localEngineMachine);
  const runs = $derived(filteredWorkflowRunRecords());
  const selected = $derived(selectedWorkflowRunRecord());
  const orderedNodes = $derived(selected ? orderWorkflowNodes(selected) : []);
  const waitingNode = $derived(selected?.nodes.find((node) => node.state === 'waiting-approval') ?? null);
  const pausedNode = $derived(selected?.nodes.find((node) => node.state === 'waiting-input') ?? null);
  const openStep = $derived(selected?.nodes.find((node) => node.nodeId === openStepId) ?? null);
  const failedNode = $derived(selected?.nodes.find((node) => node.state === 'failed') ?? null);
  const runningNode = $derived(selected?.nodes.find((node) => node.state === 'running') ?? null);
  const runningDefinition = $derived(
    runningNode ? selected?.definition.nodes.find((node) => node.id === runningNode.nodeId) ?? null : null
  );
  const stale = $derived(
    Boolean(
      runningNode?.startedAtMs &&
        runningDefinition &&
        now - runningNode.startedAtMs >= runningDefinition.timeoutSeconds * 1000
    )
  );
  const shownTimeline = $derived(timeline && selected && timeline.runId === selected.id ? timeline : null);
  const timelineKey = $derived(visible && selected ? `${selected.id}\n${selected.updatedAtMs}` : '');
  const completedCount = $derived(
    selected?.nodes.filter((node) => ['completed', 'skipped'].includes(node.state)).length ?? 0
  );

  const resolvedProjectId = $derived.by(() => {
    const selectedSession = sessionSelectionStore.selected;
    if (selectedSession?.projectId) return selectedSession.projectId;
    if (!root) return null;
    return projectDirectoryStore.list.find((p) => root.startsWith(p.rootPath))?.id ?? null;
  });

  let lastStreamRev = -1;

  $effect(() => {
    if (!visible) return;
    const owner = machine;
    const projectId = resolvedProjectId;
    return untrack(() => {
      const generation = ++loadGeneration;
      const signal = loadScope.next();
      void refresh(signal, generation, owner);
      void loadWorkflowFiles(projectId, owner, signal);
      const stopReconnect = socketConnectionStore.onReconnected(() => {
        void refresh(loadScope.next(), generation, owner);
      });
      return () => {
        stopReconnect();
        loadScope.next();
        actionScope.next();
        timelineScope.next();
        loadGeneration += 1;
        resetWorkflowRunsStore();
      };
    });
  });

  $effect(() => {
    if (!visible) return;
    const rev = engineStreamStore.revision;
    untrack(() => {
      if (lastStreamRev === -1) {
        lastStreamRev = rev;
        return;
      }
      if (rev !== lastStreamRev) {
        lastStreamRev = rev;
        void refresh(loadScope.next(), loadGeneration, machine);
      }
    });
  });

  $effect(() => {
    void workflowRunsState.selectedWorkflowRunId;
    untrack(() => {
      openStepId = null;
    });
  });

  $effect(() => {
    if (!timelineKey) return;
    const run = untrack(() => selected);
    if (!run) return;
    const owner = machine;
    untrack(() => {
      void loadTimeline(run, owner, timelineScope.next());
    });
    return () => {
      timelineScope.next();
    };
  });

  async function loadWorkflowFiles(projectId: string | null, owner: string | null, signal: AbortSignal): Promise<void> {
    if (!projectId) return;
    try {
      const files = await listWorkflowDefinitionPaths(projectId, owner, signal);
      if (signal.aborted) return;
      workflowFiles = files;
      if (!files.includes(workflowPath)) workflowPath = files[0] ?? '';
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        workflowRunsState.error = `Could not list workflows: ${workflowErrorText(error)}`;
      }
    }
  }

  async function refresh(signal: AbortSignal, generation: number, owner: string | null): Promise<void> {
    beginWorkflowRunsLoad();
    try {
      const snapshots = await listWorkflowRuns(owner, signal);
      if (signal.aborted || generation !== loadGeneration) return;
      applyWorkflowRunSnapshots(snapshots);
      if (!workflowRunsState.selectedWorkflowRunId && snapshots.length) {
        selectWorkflowRunId(snapshots[0]?.id ?? null);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error) && generation === loadGeneration) {
        failWorkflowRunsLoad(`Could not load workflows: ${workflowErrorText(error)}`);
      }
    }
  }

  async function control(label: string, action: () => Promise<WorkflowRunRecord | null>): Promise<void> {
    const signal = actionScope.next();
    const generation = loadGeneration;
    busy = label;
    workflowRunsState.error = null;
    try {
      const run = await action();
      if (signal.aborted || generation !== loadGeneration || !run) return;
      upsertWorkflowRunSnapshot(run);
      selectWorkflowRunId(run.id);
    } catch (error) {
      if (!signal.aborted && generation === loadGeneration) {
        workflowRunsState.error = `${label}: ${workflowErrorText(error)}`;
      }
    } finally {
      if (generation === loadGeneration) busy = null;
    }
  }

  function key(action: string): string {
    return `agents:${action}:${crypto.randomUUID()}`;
  }

  function retryStep(run: WorkflowRunRecord, node: WorkflowNodeRunRecord): void {
    void control('Retry', () =>
      retryWorkflowNode(
        {
          runId: run.id,
          nodeId: node.nodeId,
          engineStepId: node.engineStepId,
          expectedVersion: run.engineVersion,
          epoch: run.engineOwnerEpoch,
          idempotencyKey: key('retry')
        },
        machine
      )
    );
  }

  async function createAndStart(): Promise<void> {
    const task = { key: taskKey.trim(), title: taskTitle.trim(), body: taskBody.trim() };
    if (!task.key || !task.title || !root || !workflowPath) return;
    await control('Starting workflow', async () => {
      const created = await createWorkflowRun({
        repoRoot: root, workflowPath, task, input: {}, idempotencyKey: key('create'),
        projectId: resolvedProjectId, ownerSessionId: sessionSelectionStore.selectedId
      }, machine);
      if (!created) return null;
      if (created.state !== 'draft' && created.state !== 'paused') return created;
      return (await startWorkflowRun({ runId: created.id, expectedVersion: created.engineVersion, epoch: created.engineOwnerEpoch, idempotencyKey: key('start') }, machine)) ?? created;
    });
    if (!workflowRunsState.error) { taskKey = ''; taskTitle = ''; taskBody = ''; composing = false; }
  }

  async function safeRunMessages(runId: string, runMachine: string, signal: AbortSignal) {
    try {
      const page = await listAgentMailPage({ runId, runMachine, limit: 200 }, { signal });
      return page.items;
    } catch {
      return [];
    }
  }

  async function loadTimeline(run: WorkflowRunRecord, owner: string | null, signal: AbortSignal): Promise<void> {
    const kept = timeline?.runId === run.id ? timeline.items : [];
    timeline = { runId: run.id, items: kept, error: '', loading: true };
    const runMachine = run.engineMachine || owner || localMachine || 'local';
    try {
      const [history, mailItems] = await Promise.all([
        listWorkflowRunHistory(owner, run, signal),
        safeRunMessages(run.id, runMachine, signal)
      ]);
      if (signal.aborted) return;
      timeline = {
        runId: run.id,
        items: buildWorkflowTimeline(history, mailItems, run),
        error: '',
        loading: false
      };
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        timeline = {
          runId: run.id,
          items: kept,
          error: `Could not load the timeline: ${workflowErrorText(error)}`,
          loading: false
        };
      }
    }
  }

  function openStage(ownedId: string | null): void {
    if (!ownedId) return;
    const remoteMachine = machine && machine !== 'local' && machine !== localMachine ? machine : null;
    workbenchNavigationStore.jumpToSession({ id: ownedId, machine: remoteMachine });
  }
</script>

<div class="flex h-full min-h-0 flex-col">
  {#if workflowRunsState.error}
    <div class="mx-2 mb-2 flex min-w-0 items-start gap-2 rounded-lg bg-destructive/10 px-3 py-2 text-[13px] leading-snug text-destructive">
      <TriangleAlert class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
      <p class="min-w-0 flex-1 [overflow-wrap:anywhere]">{workflowRunsState.error}</p>
    </div>
  {/if}

  {#if selected && openStep}
    {@const status = workflowStepStatus(selected, openStep, now)}
    <div class="flex min-w-0 items-center gap-2 px-2 pb-2" data-testid="workflow-step-header">
      <Button variant="ghost" size="sm" iconPosition="start" onclick={() => (openStepId = null)}>
        <ArrowLeft data-icon="inline-start" />Back
      </Button>
      <span class="min-w-0 flex-1 truncate text-[13px] font-medium">{workflowStepTitle(selected, openStep.nodeId)}</span>
      {#if status.chip}
        <Chip tone={status.tone}>{status.chip}</Chip>
      {:else if openStep.state === 'completed'}
        <Chip tone="good">completed</Chip>
      {:else if status.notRun}
        <Chip tone="count">not run</Chip>
      {/if}
      {#if openStep.provider && openStep.startedAtMs && openStep.ownedId}
        <Button variant="ghost" size="sm" iconPosition="start" onclick={() => openStage(openStep.ownedId)}>
          <MessageSquare data-icon="inline-start" />Open chat
        </Button>
      {/if}
    </div>
    <ScrollArea class="min-h-0 flex-1">
      <div class="px-2 pb-3">
        <WorkflowStepDetails
          node={openStep}
          {status}
          kind={openStep.provider ? `${openStep.provider} agent · ${openStep.roleId}` : 'Run by Assembly'}
          duration={workflowNodeElapsed(openStep, now)}
          busy={busy !== null}
          onRetry={openStep.state === 'failed' ? () => retryStep(selected, openStep) : null}
          rounds={shownTimeline?.items.filter((item) => item.nodeId === openStep.nodeId
            && ['review', 'checks', 'finish', 'failed', 'timeout', 'waiting'].includes(item.kind)) ?? []}
        />
      </div>
    </ScrollArea>
  {/if}

  <div class="flex min-h-0 flex-1 flex-col" class:hidden={openStep !== null}>
    <div class="flex min-w-0 items-center gap-3 pr-2 pb-2 pl-5">
      <p class="min-w-0 flex-1 text-sm leading-snug text-muted-foreground">
        Runs from <code>.assembly/workflows/</code> in this project.
      </p>
      <Button size="sm" variant={composing ? 'secondary' : 'default'} onclick={() => (composing = !composing)}>
        <Plus />
        New
      </Button>
    </div>

    {#if composing}
      <WorkflowRunComposeForm
        {workflowFiles}
        bind:workflowPath
        bind:taskKey
        bind:taskTitle
        bind:taskBody
        canSubmit={Boolean(taskKey.trim() && taskTitle.trim() && root && workflowPath && busy === null)}
        onSubmit={() => void createAndStart()}
      />
    {/if}

    {#if workflowRunsState.loading && runs.length === 0}
      <div class="flex items-center gap-2 px-3 py-4 text-sm text-muted-foreground"><WorkingSpinner size={14} /> Loading workflows…</div>
    {:else if runs.length === 0}
      <div class="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center">
        <p class="font-medium">No workflows yet</p>
        <p class="max-w-72 text-sm text-muted-foreground">Start a run from one of this project's workflow files.</p>
      </div>
    {:else}
      <ScrollArea class="min-h-0 flex-1">
        <div class="flex min-w-0 flex-col gap-2 px-2 pb-3">
          <Card.Root size="sm" class="gap-1.5 bg-foreground/8">
            <Card.Header>{@render heading('Runs', runs.length)}</Card.Header>
            <Card.Content class="flex flex-col gap-0.5 px-1">
              {#each runs as run (run.id)}
                <button
                  type="button"
                  aria-current={selected?.id === run.id ? 'true' : undefined}
                  class="flex min-w-0 items-center gap-3 rounded-lg px-2 py-1.5 text-left outline-none transition-colors focus-visible:ring-3 focus-visible:ring-ring/50 {selected?.id === run.id ? 'bg-secondary' : 'hover:bg-accent/60'}"
                  onclick={() => selectWorkflowRunId(run.id)}
                >
                  <span class="flex min-w-0 flex-1 flex-col gap-0.5">
                    <span class="truncate text-[13px] leading-snug font-medium" title={workflowRunTitle(run)}>{workflowRunTitle(run)}</span>
                    <span class="truncate text-sm text-muted-foreground tabular-nums">{run.phase} · {run.nodes.filter((node) => ['completed', 'skipped'].includes(node.state)).length}/{run.nodes.length} steps</span>
                  </span>
                  <Chip tone={workflowRunTone(run)}>{run.state}</Chip>
                </button>
              {/each}
            </Card.Content>
          </Card.Root>

          {#if selected}
            {@const stopped = workflowStoppedLine(selected, failedNode)}
            <Card.Root size="sm" class="gap-3 bg-foreground/8">
              <Card.Header>
                <div class="flex min-w-0 items-start gap-3">
                  <div class="flex min-w-0 flex-1 flex-col gap-0.5">
                    <h3 class="text-(length:--text-body) leading-snug font-semibold [overflow-wrap:anywhere]">{workflowRunTitle(selected)}</h3>
                    <p class="truncate text-sm text-muted-foreground">{selected.definition.name} · {completedCount} of {selected.nodes.length} steps done</p>
                  </div>
                  <Chip tone={workflowRunTone(selected)}>{selected.state}</Chip>
                </div>
              </Card.Header>
              <Card.Content class="flex flex-col gap-3">
                <WorkflowPipelineStrip
                  segments={orderedNodes.map((node) => {
                    const status = workflowStepStatus(selected, node, now);
                    const state = status.chip ?? (node.state === 'completed' ? 'completed' : status.notRun ? 'not run' : 'waiting');
                    return { key: node.nodeId, title: workflowStepTitle(selected, node.nodeId), tone: status.tone, label: status.summary, state, attempt: node.attempt };
                  })}
                  onSelect={(nodeId) => (openStepId = nodeId)}
                />

                {#if stopped && failedNode}
                  <div class="flex min-w-0 items-center gap-2 rounded-lg bg-destructive/10 py-1.5 pr-1.5 pl-2.5 text-[13px] leading-snug text-destructive">
                    <TriangleAlert class="size-3.5 shrink-0" aria-hidden="true" />
                    <p class="min-w-0 flex-1 [overflow-wrap:anywhere]">{stopped}</p>
                    <Button size="sm" variant="outline" disabled={busy !== null} onclick={() => retryStep(selected, failedNode)}><RotateCcw />Retry</Button>
                  </div>
                {/if}

                {#if stale}
                  <p class="flex items-start gap-2 rounded-lg bg-muted px-2.5 py-2 text-sm text-foreground">
                    <TriangleAlert class="mt-0.5 size-3.5 shrink-0" />
                    This stage has passed its expected time. It is still running; review or stop it when ready.
                  </p>
                {/if}

                <div class="flex flex-wrap items-center gap-2">
                  {#if selected.state === 'draft' || selected.state === 'queued'}
                    <Button size="sm" disabled={busy !== null} onclick={() => void control('Start', () => startWorkflowRun({ runId: selected.id, expectedVersion: selected.engineVersion, epoch: selected.engineOwnerEpoch, idempotencyKey: key('start') }, machine))}><Play />Start</Button>
                  {:else if selected.state === 'paused'}
                    <Button size="sm" disabled={busy !== null} onclick={() => void control('Resume', () => resumeWorkflowRun({ runId: selected.id, expectedVersion: selected.engineVersion, epoch: selected.engineOwnerEpoch, idempotencyKey: key('resume') }, machine))}><Play />Resume</Button>
                  {:else if selected.state === 'running'}
                    <Button size="sm" variant="outline" disabled={busy !== null} onclick={() => void control('Pause', () => pauseWorkflowRun({ runId: selected.id, expectedVersion: selected.engineVersion, epoch: selected.engineOwnerEpoch, idempotencyKey: key('pause') }, machine))}><Pause />Pause after stage</Button>
                  {/if}
                  {#if waitingNode}
                    <Button size="sm" disabled={busy !== null} onclick={() => void control('Approve', () => approveWorkflowGate({ runId: selected.id, nodeId: waitingNode.nodeId, engineStepId: waitingNode.engineStepId, expectedVersion: selected.engineVersion, epoch: selected.engineOwnerEpoch, approval: { approved: true }, idempotencyKey: key('approve') }, machine))}><Check />Approve handoff</Button>
                  {/if}
                  {#if pausedNode}
                    {@const node = pausedNode}
                    {@const pauseActions = supportedWorkflowWaitingActions({
                      stepKind: node.stepKind ?? node.roleId,
                      outcomeReason: node.failure?.code ?? null,
                      scopeGranted: node.scopeGranted === true
                    }).filter((action) => action.decision !== 'stop')}
                    {#each pauseActions as action (action.decision)}
                      <Button
                        size="sm"
                        variant={action.primary ? 'default' : 'outline'}
                        disabled={busy !== null}
                        onclick={() =>
                          void control(action.label, () =>
                            answerWorkflowPause(
                              {
                                runId: selected.id,
                                nodeId: node.nodeId,
                                engineStepId: node.engineStepId,
                                stepKind: node.stepKind ?? node.roleId,
                                outcomeReason: node.failure?.code ?? null,
                                scopeGranted: node.scopeGranted === true,
                                expectedVersion: selected.engineVersion,
                                epoch: selected.engineOwnerEpoch,
                                decision: action.decision,
                                reply: null,
                                idempotencyKey: key('answer')
                              },
                              machine
                            )
                          )}
                      >
                        {#if action.decision === 'retry'}
                          <RotateCcw />
                        {:else if action.decision === 'approve' || action.decision === 'continue'}
                          <Check />
                        {/if}
                        {action.label}
                      </Button>
                    {/each}
                  {/if}
                  {#if failedNode && !stopped}
                    <Button size="sm" variant="outline" disabled={busy !== null} onclick={() => retryStep(selected, failedNode)}><RotateCcw />Retry stage</Button>
                  {/if}
                  <Button size="sm" variant="secondary" onclick={() => onShowMessages(selected.id, workflowRunTitle(selected), selected.engineMachine)}><MessagesSquare />Messages</Button>
                  {#if !['completed', 'cancelled', 'failed'].includes(selected.state)}
                    <Button size="sm" variant="destructive" class="ml-auto" disabled={busy !== null} onclick={() => void control('Stop', () => cancelWorkflowRun({ runId: selected.id, expectedVersion: selected.engineVersion, epoch: selected.engineOwnerEpoch, idempotencyKey: key('cancel') }, machine))}><CircleStop />Stop</Button>
                  {/if}
                </div>
              </Card.Content>
            </Card.Root>

            <Card.Root size="sm" class="gap-1.5 bg-foreground/8">
              <Card.Header>{@render heading('Steps', selected.nodes.length)}</Card.Header>
              <Card.Content class="px-1">
                <ol class="m-0 flex min-w-0 list-none flex-col gap-0.5 p-0">
                  {#each orderedNodes as node (node.id)}
                    {@const status = workflowStepStatus(selected, node, now)}
                    <li class="min-w-0">
                      <button
                        type="button"
                        class="group flex w-full min-w-0 items-center gap-3 rounded-lg px-2 py-1.5 text-left outline-none transition-colors hover:bg-accent/60 focus-visible:ring-3 focus-visible:ring-ring/50"
                        onclick={() => (openStepId = node.nodeId)}
                      >
                        {@render stateIcon(node, status)}
                        <span class="flex min-w-0 flex-1 flex-col gap-0.5">
                          <span class="truncate text-[13px] leading-snug font-medium" class:text-muted-foreground={status.notRun}>{workflowStepTitle(selected, node.nodeId)}</span>
                          <span class="truncate text-sm text-muted-foreground tabular-nums">{node.state === 'completed' ? workflowStepMeta(node, now) : status.summary}</span>
                        </span>
                        {#if node.attempt > 1}
                          <span class="shrink-0 text-sm text-muted-foreground tabular-nums" title={`Ran ${node.attempt} times`}>×{node.attempt}</span>
                        {/if}
                        {#if status.chip}<Chip tone={status.tone}>{status.chip}</Chip>{/if}
                        <ChevronRight class="size-4 shrink-0 text-muted-foreground group-hover:text-foreground" aria-hidden="true" />
                      </button>
                    </li>
                  {/each}
                </ol>
              </Card.Content>
            </Card.Root>

            <WorkflowTimeline
              items={shownTimeline?.items ?? []}
              loading={shownTimeline?.loading ?? true}
              error={shownTimeline?.error ?? ''}
              local={!machine}
              machine={selected.engineMachine ?? machine}
              onOpenStep={(nodeId) => (openStepId = nodeId)}
            />
          {/if}
        </div>
      </ScrollArea>
    {/if}
  </div>
</div>

{#snippet heading(label: string, count: number)}
  <div class="flex min-w-0 items-center gap-2">
    <h3 class="min-w-0 flex-1 truncate text-[13px] leading-tight font-semibold text-foreground">{label}</h3>
    {#if count > 0}<Chip tone="count">{count}</Chip>{/if}
  </div>
{/snippet}

{#snippet stateIcon(node: WorkflowNodeRunRecord, status: WorkflowStepStatus)}
  <span class="flex size-5 shrink-0 items-center justify-center [&>svg]:size-4" aria-hidden="true">
    {#if node.state === 'completed'}
      <CircleCheck class="text-[var(--color-good)]" />
    {:else if node.state === 'failed'}
      <CircleX class="text-[var(--color-bad)]" />
    {:else if status.tone === 'live'}
      <CircleDot class="text-[var(--color-live)]" />
    {:else if status.tone === 'attention'}
      <CircleAlert class="text-[var(--color-attention)]" />
    {:else if status.notRun}
      <CircleDashed class="text-muted-foreground" />
    {:else if status.chip === 'stopped'}
      <CircleMinus class="text-muted-foreground" />
    {:else}
      <Circle class="text-muted-foreground" />
    {/if}
  </span>
{/snippet}

<!--
  WorkflowsPage.svelte — every workflow run on one full page.
  Board shows each run in the column of the step it is at; a card opens
  that run's page, with its Map, Project, Cost, and Review/Proof close-up.
-->
<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import CircleStop from '@lucide/svelte/icons/circle-stop';
  import Pause from '@lucide/svelte/icons/pause';
  import Play from '@lucide/svelte/icons/play';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';
  import { untrack } from 'svelte';

  import { listAgentMailPage } from '@/features/agent-mail';
  import { engineStreamStore, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { backendClockStore, createAbortScope, parseRemoteWorkspacePath } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import * as Breadcrumb from '@/shared/ui/breadcrumb';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as Tabs from '@/shared/ui/tabs';
  import {
    answerWorkflowPause,
    approveWorkflowGate,
    cancelWorkflowRun,
    fetchSingleWorkflowRun,
    listWorkflowRunHistory,
    listWorkflowRuns,
    pauseWorkflowRun,
    readWorkflowUsage,
    resumeWorkflowRun,
    retryWorkflowNode,
    snapshotWorkflowRunsFromStream
  } from '../api/workflowEngineClient';
  import {
    currentWorkflowStep,
    workflowCostText,
    workflowRunTask,
    workflowShortDuration
  } from '../model/workflowBoardProjection';
  import { workflowCloseupKind } from '../model/workflowCloseupProjection';
  import {
    buildWorkflowProjectIndex,
    buildWorkflowProjectProgress
  } from '../model/workflowProjectProjection';
  import {
    workflowErrorText,
    type WorkflowPauseDecision,
    type WorkflowRunRecord,
    type WorkflowUsageRow
  } from '../model/workflowRecords';
  import { buildWorkflowTimeline, type WorkflowTimelineItem } from '../model/workflowTimelineProjection';
  import WorkflowBoard from './WorkflowBoard.svelte';
  import WorkflowCost from './WorkflowCost.svelte';
  import WorkflowMap from './WorkflowMap.svelte';
  import WorkflowProject from './WorkflowProject.svelte';
  import WorkflowStageCloseup from './WorkflowStageCloseup.svelte';
  import WorkflowStepPanel from './WorkflowStepPanel.svelte';

  interface Props {
    root: string;
    machine?: string | null;
    onBack: () => void;
  }

  let { root, machine: explicitMachine = null, onBack }: Props = $props();

  const localMachine = $derived(socketConnectionStore.localEngineMachine);
  const machine = $derived(explicitMachine ?? parseRemoteWorkspacePath(root)?.machine ?? null);
  const isLocalMachine = $derived(!machine || machine === 'local' || machine === localMachine);
  const now = $derived(backendClockStore.nowMs);

  let screen: HTMLDivElement | undefined = $state();
  let runs = $state<WorkflowRunRecord[]>([]);
  let loaded = $state(false);
  let error = $state('');
  let openRunId = $state<string | null>(null);
  let runTab = $state('map');
  let chosenStepId = $state<string | null>(null);
  let closeupId = $state<string | null>(null);
  let busy = $state(false);
  let timeline = $state<{ runId: string; items: WorkflowTimelineItem[]; loading: boolean; error: string } | null>(null);
  let boardUsage = $state<WorkflowUsageRow[]>([]);
  let runUsage = $state<WorkflowUsageRow[] | null>(null);

  const openRun = $derived(runs.find((run) => run.id === openRunId) ?? null);
  const openProject = $derived(openRun ? buildWorkflowProjectProgress(openRun, buildWorkflowProjectIndex(runs)) : null);
  const shownStep = $derived(
    openRun ? openRun.nodes.find((node) => node.nodeId === chosenStepId) ?? currentWorkflowStep(openRun) : null
  );
  const ENDED = ['completed', 'cancelled', 'failed'];

  const lifeScope = createAbortScope();
  const readScope = createAbortScope();
  const usageScope = createAbortScope();
  const timelineScope = createAbortScope();
  let lastStreamRev = -1;

  $effect(() => {
    screen?.focus();
  });

  $effect(() =>
    untrack(() => {
      const stopReconnect = socketConnectionStore.onReconnected(() => void readAll());
      return () => {
        stopReconnect();
        lifeScope.dispose();
        readScope.dispose();
        usageScope.dispose();
        timelineScope.dispose();
      };
    })
  );

  $effect(() => {
    const targetMachine = machine;
    if (!targetMachine || targetMachine === 'local' || targetMachine === localMachine) return;
    return untrack(() => {
      const stopRemoteRuns = engineStreamStore.watchScope({ machine: targetMachine, topic: 'runs', key: null });
      return () => stopRemoteRuns();
    });
  });

  $effect(() => {
    const targetMachine = machine;
    untrack(() => {
      runs = snapshotWorkflowRunsFromStream(targetMachine);
      loaded = false;
      error = '';
      openRunId = null;
      chosenStepId = null;
      closeupId = null;
      timeline = null;
      boardUsage = [];
      runUsage = null;
      void readAll();
    });
  });

  $effect(() => {
    const rev = engineStreamStore.revision;
    untrack(() => {
      if (lastStreamRev === -1) {
        lastStreamRev = rev;
        return;
      }
      if (rev !== lastStreamRev) {
        lastStreamRev = rev;
        void readAll();
      }
    });
  });

  function upsert(run: WorkflowRunRecord): void {
    const index = runs.findIndex((candidate) => candidate.id === run.id);
    if (index < 0) runs = [...runs, run];
    else if (run.lastSequence >= runs[index].lastSequence) runs[index] = run;
  }

  const costOf = (run: WorkflowRunRecord): string =>
    workflowCostText(boardUsage.filter((row) => row.nodeRunId.startsWith(`${run.id}:`)));

  async function readAll(): Promise<void> {
    const signal = readScope.next();
    try {
      const next = await listWorkflowRuns(machine, signal, 'workflow:page-runs');
      if (signal.aborted) return;
      runs = next;
      error = '';
      if (!openRunId) void loadBoardUsage(next);
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        error = `Could not load workflows: ${workflowErrorText(cause)}`;
      }
    } finally {
      if (!signal.aborted) loaded = true;
    }
  }

  async function loadBoardUsage(list: readonly WorkflowRunRecord[]): Promise<void> {
    const signal = usageScope.next();
    try {
      const rows = await readWorkflowUsage(machine, null, list, signal);
      if (!signal.aborted) boardUsage = rows;
    } catch {
      // Board shows no cost rather than an error; Cost tab reports failures.
    }
  }

  $effect(() => {
    const run = runTab === 'cost' ? openRun : null;
    if (!run) return;
    const signal = usageScope.next();
    untrack(() => void loadRunUsage(run, signal));
    return () => usageScope.next();
  });

  async function loadRunUsage(run: WorkflowRunRecord, signal: AbortSignal): Promise<void> {
    try {
      const rows = await readWorkflowUsage(machine, run, [run], signal);
      if (!signal.aborted) runUsage = rows;
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        error = `Could not read the run's usage: ${workflowErrorText(cause)}`;
      }
    }
  }

  const timelineKey = $derived(openRun ? `${openRun.id}\n${openRun.updatedAtMs}` : '');
  $effect(() => {
    if (!timelineKey) return;
    const run = untrack(() => openRun);
    if (!run) return;
    const signal = timelineScope.next();
    const kept = untrack(() => (timeline?.runId === run.id ? timeline.items : []));
    timeline = { runId: run.id, items: kept, loading: true, error: '' };
    void loadTimeline(run, kept, signal);
    return () => timelineScope.next();
  });

  async function safeRunMessages(runId: string, runMachine: string, signal: AbortSignal) {
    try {
      const page = await listAgentMailPage({ runId, runMachine, limit: 200 }, { signal });
      return page.items;
    } catch {
      return [];
    }
  }

  async function loadTimeline(
    run: WorkflowRunRecord,
    kept: WorkflowTimelineItem[],
    signal: AbortSignal
  ): Promise<void> {
    const runMachine = run.engineMachine || machine || localMachine || 'local';
    try {
      const [history, mailItems] = await Promise.all([
        listWorkflowRunHistory(machine, run, signal),
        safeRunMessages(run.id, runMachine, signal)
      ]);
      if (!signal.aborted) {
        timeline = {
          runId: run.id,
          items: buildWorkflowTimeline(history, mailItems, run),
          loading: false,
          error: ''
        };
      }
    } catch (cause) {
      if (!signal.aborted && !isSocketAbort(cause)) {
        timeline = {
          runId: run.id,
          items: kept,
          loading: false,
          error: `Could not load the log: ${workflowErrorText(cause)}`
        };
      }
    }
  }

  const key = (action: string): string => `workflows-screen:${action}:${crypto.randomUUID()}`;

  async function control(label: string, action: () => Promise<WorkflowRunRecord | null>): Promise<void> {
    busy = true;
    error = '';
    try {
      const run = await action();
      if (!lifeScope.signal.aborted && run) upsert(run);
    } catch (cause) {
      if (!lifeScope.signal.aborted) error = `${label}: ${workflowErrorText(cause)}`;
    } finally {
      busy = false;
    }
  }

  function answer(
    run: WorkflowRunRecord,
    step: { nodeId: string; engineStepId?: string; stepKind?: string; roleId: string; failure: { code: string } | null; scopeGranted?: boolean },
    decision: WorkflowPauseDecision
  ): void {
    void control('Answer', () =>
      answerWorkflowPause(
        {
          runId: run.id,
          nodeId: step.nodeId,
          engineStepId: step.engineStepId,
          stepKind: step.stepKind ?? step.roleId,
          outcomeReason: step.failure?.code ?? null,
          scopeGranted: step.scopeGranted === true,
          expectedVersion: run.engineVersion,
          epoch: run.engineOwnerEpoch,
          decision,
          reply: null,
          idempotencyKey: key('answer')
        },
        machine
      )
    );
  }

  function openChat(ownedId: string): void {
    if (!ownedId) return;
    const remoteMachine = machine && machine !== 'local' && machine !== localMachine ? machine : null;
    workbenchNavigationStore.jumpToSession({ id: ownedId, machine: remoteMachine });
    onBack();
  }

  async function refreshSingleRun(runId: string): Promise<void> {
    const signal = readScope.next();
    try {
      const fresh = await fetchSingleWorkflowRun(runId, machine, signal);
      if (!signal.aborted && fresh) upsert(fresh);
    } catch {
      // Keep the run summary already on screen if single-run refresh fails.
    }
  }

  function openRunPage(runId: string | null): void {
    openRunId = runId;
    chosenStepId = null;
    closeupId = null;
    runTab = 'map';
    timeline = null;
    runUsage = null;
    if (runId) {
      void refreshSingleRun(runId);
    } else {
      void loadBoardUsage(runs);
    }
  }
  function handleWindowKeydown(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || event.defaultPrevented) return;
    if (document.querySelector('[data-occludes-chat]')) return;
    event.preventDefault();
    if (closeupId) closeupId = null;
    else if (openRun) openRunPage(null);
    else onBack();
  }
</script>

<svelte:window onkeydown={handleWindowKeydown} />

<div
  bind:this={screen}
  class="workflows-screen"
  tabindex="-1"
  role="region"
  aria-label="Workflows"
  data-testid="workflows-screen"
>
  <header class="flex min-w-0 items-center gap-3">
    <Button
      variant="ghost"
      size="sm"
      onclick={() => (closeupId ? (closeupId = null) : openRun ? openRunPage(null) : onBack())}
    >
      <ArrowLeft />Back
    </Button>
    <Breadcrumb.Root class="min-w-0">
      <Breadcrumb.List class="flex-nowrap text-[13px]">
        {#if openRun}
          {@const task = workflowRunTask(openRun)}
          <Breadcrumb.Item>
            <Breadcrumb.Link>
              {#snippet child({ props })}<button type="button" class="{props.class} rounded-md outline-none focus-visible:ring-3 focus-visible:ring-ring/50" onclick={() => openRunPage(null)}>Workflows</button>{/snippet}
            </Breadcrumb.Link>
          </Breadcrumb.Item>
          <Breadcrumb.Separator class="flex items-center" />
          {#if closeupId}
            <Breadcrumb.Item class="min-w-0">
              <Breadcrumb.Link>
                {#snippet child({ props })}<button type="button" class="{props.class} truncate rounded-md outline-none focus-visible:ring-3 focus-visible:ring-ring/50" onclick={() => (closeupId = null)}>{task.key ? `${task.key} · ` : ''}{task.title}</button>{/snippet}
              </Breadcrumb.Link>
            </Breadcrumb.Item>
            <Breadcrumb.Separator class="flex items-center" />
            <Breadcrumb.Item class="shrink-0"><Breadcrumb.Page>{openRun.definition.nodes.find((item) => item.id === closeupId)?.title || closeupId}</Breadcrumb.Page></Breadcrumb.Item>
          {:else}
            <Breadcrumb.Item class="min-w-0"><Breadcrumb.Page class="truncate">{task.key ? `${task.key} · ` : ''}{task.title}</Breadcrumb.Page></Breadcrumb.Item>
          {/if}
        {:else}
          <Breadcrumb.Item><Breadcrumb.Page>Workflows</Breadcrumb.Page></Breadcrumb.Item>
        {/if}
      </Breadcrumb.List>
    </Breadcrumb.Root>
    {#if openRun}
      <Tabs.Root bind:value={runTab} class="ml-auto">
        <Tabs.List>
          <Tabs.Trigger value="map">Map</Tabs.Trigger>
          {#if openProject}<Tabs.Trigger value="project">Project</Tabs.Trigger>{/if}
          <Tabs.Trigger value="cost">Cost</Tabs.Trigger>
        </Tabs.List>
      </Tabs.Root>
    {/if}
  </header>

  {#if error}
    <p class="flex items-start gap-2 rounded-lg bg-destructive/10 px-3 py-2 text-[13px] text-destructive">
      <TriangleAlert class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />{error}
    </p>
  {/if}

  {#if openRun}
    {@const run = openRun}
    <div class="flex min-w-0 flex-wrap items-center gap-2">
      <Chip tone="neutral">{run.definition.name}</Chip>
      <Chip tone={run.state === 'failed' ? 'bad' : run.state === 'completed' ? 'good' : ENDED.includes(run.state) ? 'neutral' : run.state.startsWith('waiting') ? 'attention' : 'live'}>
        {run.state} · {workflowShortDuration((ENDED.includes(run.state) ? run.updatedAtMs : now) - run.createdAtMs)}
      </Chip>
      <span class="ml-auto flex gap-2">
        {#if run.state === 'running'}
          <Button size="sm" variant="ghost" disabled={busy} onclick={() => void control('Pause', () => pauseWorkflowRun({ runId: run.id, expectedVersion: run.engineVersion, epoch: run.engineOwnerEpoch, idempotencyKey: key('pause') }, machine))}><Pause />Pause after this step</Button>
        {:else if run.state === 'paused'}
          <Button size="sm" variant="ghost" disabled={busy} onclick={() => void control('Resume', () => resumeWorkflowRun({ runId: run.id, expectedVersion: run.engineVersion, epoch: run.engineOwnerEpoch, idempotencyKey: key('resume') }, machine))}><Play />Resume</Button>
        {/if}
        {#if !ENDED.includes(run.state)}
          <Button size="sm" variant="ghost" disabled={busy} onclick={() => void control('Stop', () => cancelWorkflowRun({ runId: run.id, expectedVersion: run.engineVersion, epoch: run.engineOwnerEpoch, idempotencyKey: key('cancel') }, machine))}><CircleStop />Stop run</Button>
        {/if}
      </span>
    </div>
    {#if runTab === 'map' && closeupId}
      <WorkflowStageCloseup {run} nodeId={closeupId} {machine} />
    {:else if runTab === 'map'}
      <WorkflowMap {run} {now} selectedId={shownStep?.nodeId ?? null} onSelect={(nodeId) => (chosenStepId = nodeId)} onCloseup={(nodeId) => (closeupId = nodeId)} />
      {#if shownStep}
        {@const step = shownStep}
        <WorkflowStepPanel
          {run}
          node={step}
          {now}
          {busy}
          local={isLocalMachine}
          timeline={timeline?.runId === run.id ? timeline : { items: [], loading: true, error: '' }}
          onAnswer={(decision) => answer(run, step, decision)}
          onApprove={() => void control('Approve', () => approveWorkflowGate({ runId: run.id, nodeId: step.nodeId, engineStepId: step.engineStepId, expectedVersion: run.engineVersion, epoch: run.engineOwnerEpoch, approval: { approved: true }, idempotencyKey: key('approve') }, machine))}
          onRetry={() => void control('Retry', () => retryWorkflowNode({ runId: run.id, nodeId: step.nodeId, engineStepId: step.engineStepId, expectedVersion: run.engineVersion, epoch: run.engineOwnerEpoch, idempotencyKey: key('retry') }, machine))}
          onOpenChat={() => openChat(step.ownedId)}
          onCloseup={workflowCloseupKind(run, step.nodeId) ? () => (closeupId = step.nodeId) : null}
        />
      {/if}
    {:else if runTab === 'project' && openProject}
      <WorkflowProject {run} progress={openProject} {costOf} onOpen={openRunPage} />
    {:else}
      <WorkflowCost {run} rows={runUsage} {now} />
    {/if}
  {:else if loaded && runs.length === 0 && !error}
    <p class="text-[13px] text-muted-foreground">No workflow runs yet.</p>
  {:else if runs.length}
    <WorkflowBoard {runs} {now} {costOf} onOpen={openRunPage} />
  {/if}
</div>

<style>
  .workflows-screen {
    position: absolute;
    inset: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    gap: var(--space-3);
    min-height: 0;
    padding: var(--space-3) var(--space-5) var(--space-5);
    background: var(--color-bg);
    outline: none;
  }
</style>

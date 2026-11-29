<!-- Agents > Inbox: workflow steps and sessions on every machine that are waiting on the owner. -->
<script lang="ts">
  import { untrack } from 'svelte';
  import Check from '@lucide/svelte/icons/check';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import RotateCcw from '@lucide/svelte/icons/rotate-ccw';
  import CircleStop from '@lucide/svelte/icons/circle-stop';

  import type { SessionSummary } from '@/entities/session';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import {
    answerWorkflowPause,
    approveWorkflowGate,
    listWorkflowOwnerInboxSteps
  } from '../api/workflowEngineClient';
  import { supportedWorkflowWaitingActions } from '../model/workflowEngineMapper';
  import {
    workflowErrorText,
    type WorkflowOwnerInboxStep,
    type WorkflowPauseDecision
  } from '../model/workflowRecords';
  import { workflowWaitingSessionLabel } from '../model/workflowRunsPresentation';

  interface Props {
    visible: boolean;
    sessions: SessionSummary[];
    onStepCountChange?: (count: number) => void;
  }

  let { visible, sessions, onStepCountChange }: Props = $props();

  let busy = $state(false);
  let error = $state('');
  let refreshNonce = $state(0);

  const lifeScope = createAbortScope();
  const localMachine = $derived(socketConnectionStore.localEngineMachine);

  const steps = $derived.by(() => {
    void refreshNonce;
    void engineStreamStore.revision;
    return listWorkflowOwnerInboxSteps();
  });

  $effect(() => {
    const count = steps.length;
    untrack(() => onStepCountChange?.(count));
  });

  $effect(() => {
    if (!visible) return;
    return untrack(() => {
      busy = false;
      return () => {
        lifeScope.next();
      };
    });
  });

  async function act(
    label: string,
    step: WorkflowOwnerInboxStep,
    decision: 'approve' | WorkflowPauseDecision
  ): Promise<void> {
    const signal = lifeScope.signal;
    busy = true;
    error = '';
    const targetMachine = step.machine === localMachine ? null : step.machine;
    const idempotencyKey = `agents:inbox:${crypto.randomUUID()}`;
    try {
      if (decision === 'approve' && step.stepKind === 'gate') {
        await approveWorkflowGate(
          {
            runId: step.runId,
            nodeId: step.nodeId,
            engineStepId: step.engineStepId,
            expectedVersion: step.engineRunVersion,
            epoch: step.engineOwnerEpoch,
            approval: { approved: true },
            idempotencyKey
          },
          targetMachine
        );
      } else {
        await answerWorkflowPause(
          {
            runId: step.runId,
            nodeId: step.nodeId,
            engineStepId: step.engineStepId,
            stepKind: step.stepKind,
            outcomeReason: step.outcomeReason,
            scopeGranted: step.scopeGranted,
            expectedVersion: step.engineRunVersion,
            epoch: step.engineOwnerEpoch,
            decision,
            reply: null,
            idempotencyKey
          },
          targetMachine
        );
      }
      if (!signal.aborted) refreshNonce += 1;
    } catch (cause) {
      if (!signal.aborted) {
        refreshNonce += 1;
        error = `${label}: ${workflowErrorText(cause)}`;
      }
    }
    if (!signal.aborted) busy = false;
  }

  function openSession(ownedId: string, machine: string | null = null): void {
    const remoteMachine = machine && machine !== 'local' && machine !== localMachine ? machine : null;
    workbenchNavigationStore.jumpToSession({ id: ownedId, machine: remoteMachine });
  }
</script>

<div class="flex h-full min-h-0 flex-col" data-testid="owner-inbox">
  <div class="flex min-w-0 items-center gap-2 border-b border-border px-3 py-2">
    <p class="min-w-0 flex-1 truncate text-sm text-muted-foreground">Steps and sessions waiting for you.</p>
    <Button size="sm" variant="ghost" disabled={busy} onclick={() => (refreshNonce += 1)}><RefreshCw />Refresh</Button>
  </div>
  {#if error}<p role="alert" class="px-3 py-2 text-sm text-destructive">{error}</p>{/if}

  {#if steps.length === 0 && sessions.length === 0}
    <EmptyState title="Nothing is waiting for you." />
  {:else}
    <ScrollArea class="min-h-0 flex-1">
      <ul class="flex flex-col gap-1 p-2">
        {#each steps as step (`${step.machine}:${step.runId}:${step.engineStepId}`)}
          <li class="flex min-w-0 flex-col gap-1.5 rounded-lg px-2 py-2">
            <span class="flex w-full min-w-0 items-center gap-2 text-sm">
              <span class="min-w-0 flex-1 truncate font-medium">
                {step.taskKey || step.workflowName ? [step.taskKey, step.workflowName].filter(Boolean).join(' · ') : step.runId}
              </span>
              <Chip tone="attention">{step.state === 'waiting-approval' ? 'Approval' : 'Answer'}</Chip>
            </span>
            <span class="truncate text-sm text-muted-foreground">
              {step.nodeId}{step.machine !== localMachine && step.machine !== 'local' ? ` · ${step.machine}` : ''}
            </span>
            {#if step.reason}<span class="line-clamp-3 text-[13px]" title={step.reason}>{step.reason}</span>{/if}
            <span class="flex flex-wrap gap-2">
              {#each supportedWorkflowWaitingActions(step) as action (action.decision)}
                <Button
                  size="sm"
                  variant={action.primary ? 'default' : action.decision === 'stop' ? 'ghost' : 'outline'}
                  disabled={busy}
                  onclick={() => void act(action.label, step, action.decision)}
                >
                  {#if action.decision === 'retry'}
                    <RotateCcw />
                  {:else if action.decision === 'stop'}
                    <CircleStop />
                  {:else if action.decision === 'approve' || action.decision === 'continue'}
                    <Check />
                  {/if}
                  {action.label}
                </Button>
              {/each}
              {#if step.ownedId}
                {@const ownedId = step.ownedId}
                <Button size="sm" variant="ghost" onclick={() => openSession(ownedId, step.machine)}>Open</Button>
              {/if}
            </span>
          </li>
        {/each}
        {#each sessions as session (session.id)}
          <li>
            <button
              type="button"
              class="flex w-full min-w-0 items-center gap-2 rounded-lg px-2 py-2 text-left hover:bg-accent/60 focus-visible:ring-3 focus-visible:ring-ring/50"
              onclick={() => openSession(session.id, session.machine)}
            >
              <span class="min-w-0 flex-1 truncate text-[13px] font-medium">{session.title || session.id}</span>
              <Chip tone="attention">{workflowWaitingSessionLabel(session)}</Chip>
            </button>
          </li>
        {/each}
      </ul>
    </ScrollArea>
  {/if}
</div>

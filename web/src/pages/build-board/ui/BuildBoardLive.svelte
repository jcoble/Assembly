<!-- The Board's right column, built from live state: what waits on the owner, workflow runs and busy sessions. -->
<script lang="ts">
  import MessageSquarePlus from '@lucide/svelte/icons/message-square-plus';
  import Workflow from '@lucide/svelte/icons/workflow';

  import { machineDirectoryStore } from '@/entities/machine';
  import { sessionDirectoryStore, type SessionSummary } from '@/entities/session';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { cn } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { HoverActionButton, HoverActions } from '@/shared/ui/hover-actions';
  import { submitBuildBoardStepDecision } from '../api/buildBoardSource';
  import {
    sessionWaitingLabel,
    sessionWaitsOnOwner,
    type BuildBoardMachineSnapshot,
    type BuildBoardNote,
    type BuildBoardStep,
    type BuildBoardStepDecision
  } from '../model/buildBoardRecords';
  import BuildBoardNotes from './BuildBoardNotes.svelte';

  interface Props {
    boards: BuildBoardMachineSnapshot[];
    sessions: SessionSummary[];
    notion: boolean;
    signal: AbortSignal;
    onError(text: string): void;
    onReload(): void;
    onOpenSession(ownedId: string, machine?: string | null): void;
  }

  let { boards, sessions, notion, signal, onError, onReload, onOpenSession }: Props = $props();

  let busy = $state(false);
  let adding = $state<string | null>(null);

  const localMachine = $derived(socketConnectionStore.localEngineMachine);

  const openNeedSessionIds = $derived(
    new Set(
      engineStreamStore
        .topicItems('needs_me')
        .filter((item) => item.value.state === 'open' && typeof item.value.sessionId === 'string')
        .map((item) => item.value.sessionId as string)
    )
  );

  function machineName(machine: string | null | undefined): string {
    if (!machine || machine === 'local' || machine === localMachine) return 'This machine';
    return machineDirectoryStore.list.find((m) => m.name === machine)?.name ?? machine;
  }

  const steps = $derived(
    boards.flatMap((board) => board.value.steps.map((step) => ({ machine: board.machine, step })))
  );
  const runs = $derived(
    boards.flatMap((board) => board.value.runs.map((run) => ({ machine: board.machine, run })))
  );

  /** Top-level sessions at work or waiting, each with its helpers, grouped by machine. */
  const machines = $derived.by(() => {
    const groups = new Map<string, { session: SessionSummary; helpers: SessionSummary[] }[]>();
    const all = sessionDirectoryStore.list;
    for (const session of all) {
      if (session.parentSessionId) continue;
      const st = (session.status ?? '').toLowerCase();
      const waits = sessionWaitsOnOwner(session, openNeedSessionIds);
      const working = st === 'working' || st === 'running' || st === 'active' || st === 'interrupting';
      if (!waits && !working) continue;
      const helpers = all.filter(
        (helper) =>
          helper.parentSessionId === session.id &&
          helper.status !== 'done' &&
          helper.status !== 'settled' &&
          helper.status !== 'ended'
      );
      const label = machineName(session.machine);
      groups.set(label, [...(groups.get(label) ?? []), { session, helpers }]);
    }
    return [...groups];
  });

  const sessionBoard = (session: SessionSummary): string =>
    session.machine ?? localMachine ?? 'local';

  const sessionNotes = (machine: string, target: string): BuildBoardNote[] =>
    boards
      .find((board) => board.machine === machine)
      ?.value.session_notes.find((item) => item.target === target)?.notes ?? [];

  function status(session: SessionSummary): string {
    const st = (session.status ?? '').toLowerCase();
    return st === 'working' || st === 'running' || st === 'active' || st === 'interrupting' ? 'Working' : 'Idle';
  }

  const time = (ms: number): string =>
    new Date(ms).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });

  function message(cause: unknown): string {
    return cause instanceof Error ? cause.message : String(cause);
  }

  async function act(
    label: string,
    machine: string,
    step: BuildBoardStep,
    decision: BuildBoardStepDecision
  ): Promise<void> {
    busy = true;
    onError('');
    try {
      await submitBuildBoardStepDecision(machine, step, decision);
      if (!signal.aborted) onReload();
    } catch (cause) {
      if (!signal.aborted) onError(`${label}: ${message(cause)}`);
    }
    if (!signal.aborted) busy = false;
  }
</script>

{#snippet addNote(target: string)}
  <HoverActions class="flex-none" label="Note actions">
    <HoverActionButton label="Add note" size="xs" onclick={() => (adding = target)}><MessageSquarePlus /></HoverActionButton>
  </HoverActions>
{/snippet}

{#snippet notesFor(notes: BuildBoardNote[], machine: string, target: string)}
  {#if notes.length || adding === target}
    <div class="flex min-w-0 flex-col gap-1 pt-1">
      <BuildBoardNotes {notes} {machine} {target} {signal} adding={adding === target} {onError} onDone={() => (adding = null)} />
    </div>
  {/if}
{/snippet}

{#snippet sessionRow(session: SessionSummary, helpers: number)}
  {@const machine = sessionBoard(session)}
  {@const target = `session:${session.id}`}
  {@const waits = sessionWaitsOnOwner(session, openNeedSessionIds)}
  <div class="group flex min-w-0 items-center gap-1">
    <button type="button" class="srow" onclick={() => onOpenSession(session.id, session.machine)}>
      <span class="min-w-0 flex-1">
        <span class={cn('block truncate', helpers > 0 && 'font-semibold')}>{session.title || session.id}</span>
        {#if helpers}<span class="block text-xs text-(--color-text-3)">{helpers} {helpers === 1 ? 'helper' : 'helpers'}</span>{/if}
      </span>
      <span class={cn('val', !waits && status(session) === 'Idle' && 'text-(--color-text-2)')}>
        <i class={cn('dot', waits ? 'bg-(--color-attention)' : status(session) === 'Working' ? 'bg-(--color-live)' : 'bg-(--color-idle)')}></i>{waits ? sessionWaitingLabel(session) : status(session)}
      </span>
    </button>
    {@render addNote(target)}
  </div>
  <div class="pl-2">{@render notesFor(sessionNotes(machine, target), machine, target)}</div>
{/snippet}

<div class="col" data-testid="board-live">
  <section class="panel">
    <div class="ph"><h3>Messages for you</h3><span class="muted">Same as the Inbox</span><strong>{steps.length + sessions.length}</strong></div>
    {#if steps.length === 0 && sessions.length === 0}
      <p class="muted px-0.5">Nothing is waiting for you.</p>
    {:else}
      <ul class="list">
        {#each steps as { machine, step } (`${machine}:${step.run_id}:${step.engine_step_id}`)}
          <li class="msg group">
            <span class="from">
              <Workflow class="size-3.5 flex-none text-(--color-text-2)" aria-hidden="true" />
              <span class="truncate">{[notion ? step.task_key : null, step.workflow_name].filter(Boolean).join(' · ') || step.run_id}</span>
              <span class="ml-auto flex-none tabular-nums">{time(step.updated_at_ms)}</span>
              {@render addNote(`step:${step.run_id}/${step.node_id}`)}
            </span>
            <span class="from">
              <span class="truncate">{step.node_id} · {machineName(machine)}</span>
              <span class="val ml-auto"><i class="dot bg-(--color-attention)"></i>{step.state === 'waiting-approval' ? 'Needs approval' : 'Needs an answer'}</span>
            </span>
            {#if step.reason}<p class="line-clamp-3" title={step.reason}>{step.reason}</p>{/if}
            <span class="flex flex-wrap gap-1 pt-1.5">
              {#if step.state === 'waiting-approval'}
                <Button size="xs" disabled={busy} onclick={() => void act('Approve', machine, step, 'approve')}>Approve</Button>
              {:else}
                <Button size="xs" disabled={busy} onclick={() => void act('Another round', machine, step, 'another-round')}>Another round</Button>
                <Button size="xs" variant="secondary" disabled={busy} onclick={() => void act('Accept', machine, step, 'accept')}>Accept</Button>
                <Button size="xs" variant="secondary" disabled={busy} onclick={() => void act('Stop', machine, step, 'stop')}>Stop</Button>
              {/if}
              {#if step.owned_id}
                {@const ownedId = step.owned_id}
                <Button size="xs" variant="secondary" onclick={() => onOpenSession(ownedId, machine)}>Open</Button>
              {/if}
            </span>
            {@render notesFor(step.notes, machine, `step:${step.run_id}/${step.node_id}`)}
          </li>
        {/each}
        {#each sessions as session (session.id)}
          <li class="msg">{@render sessionRow(session, 0)}</li>
        {/each}
      </ul>
    {/if}
  </section>

  {#if runs.length}
    <section class="panel">
      <div class="ph"><h3>Workflow runs</h3><span class="muted">Unfinished</span><strong>{runs.length}</strong></div>
      <ul class="list">
        {#each runs as { machine, run } (`${machine}:${run.id}`)}
          {@const waiting = run.state.startsWith('waiting') || run.state === 'needs_me'}
          <li class="msg group">
            <span class="flex min-w-0 items-center gap-1.5 text-[13px]">
              <Workflow class="size-3.5 flex-none text-(--color-text-2)" aria-hidden="true" />
              <span class="min-w-0 truncate font-semibold">{run.name ?? run.id}</span>
              {#if notion && run.task_key}<span class="flex-none text-xs text-(--color-text-3)">{run.task_key}</span>{/if}
              <strong class="ml-auto flex-none text-xs tabular-nums">{run.steps_done} / {run.steps_total}</strong>
              {@render addNote(`run:${run.id}`)}
            </span>
            <span class="truncate text-xs text-(--color-text-2)">
              {[run.current_step ? `Step ${run.current_step}` : null, run.state, run.round !== null ? `round ${run.round}` : null,
                run.findings !== null ? `${run.findings} found` : null, machineName(machine)].filter(Boolean).join(' · ')}
            </span>
            {#if run.steps_total > 0}
              <span class="quota-bar"><i class={waiting ? 'bg-(--color-attention)' : 'bg-(--color-live)'} style:width={`${Math.min(100, (run.steps_done / run.steps_total) * 100)}%`}></i></span>
            {/if}
            {@render notesFor(run.notes, machine, `run:${run.id}`)}
          </li>
        {/each}
      </ul>
    </section>
  {/if}

  {#if machines.length}
    <section class="panel">
      <div class="ph"><h3>Sessions</h3><span class="muted">Busy or waiting</span><strong>{machines.reduce((total, [, rows]) => total + rows.length, 0)}</strong></div>
      {#each machines as [machine, rows] (machine)}
        <h4 class="mgrp">{machine}</h4>
        <ul class="sessions">
          {#each rows as { session, helpers } (session.id)}
            <li>
              {@render sessionRow(session, helpers.length)}
              {#if helpers.length}
                <ul class="helpers">
                  {#each helpers as helper (helper.id)}<li>{@render sessionRow(helper, 0)}</li>{/each}
                </ul>
              {/if}
            </li>
          {/each}
        </ul>
      {/each}
    </section>
  {/if}
</div>

<style>
  .col { display: flex; flex-direction: column; gap: 10px; min-width: 0; min-height: 0; overflow-y: auto; }
  .panel { display: flex; flex: none; flex-direction: column; gap: 10px; padding: 12px; border: 1px solid var(--color-border); border-radius: var(--radius-lg); background: color-mix(in srgb, var(--color-elevated) 38%, var(--color-surface)); }
  .ph { display: flex; align-items: baseline; gap: 8px; min-width: 0; padding: 0 2px; }
  h3 { margin: 0; font-size: 0.88rem; line-height: 1.35; font-weight: 600; white-space: nowrap; }
  .ph strong { margin-left: auto; font-size: 0.88rem; font-variant-numeric: tabular-nums; }
  .muted { margin: 0; min-width: 0; overflow: hidden; color: var(--color-text-2); font-size: 0.76rem; line-height: 1.45; text-overflow: ellipsis; white-space: nowrap; }
  .dot { display: inline-block; flex: none; width: 8px; height: 8px; border-radius: 2px; }
  .list, .sessions, .helpers { display: flex; flex-direction: column; margin: 0; padding: 0; list-style: none; }
  .list { gap: 8px; }
  .msg { display: flex; flex-direction: column; min-width: 0; padding: 9px 11px; border: 1px solid var(--color-border); border-radius: var(--radius-md); background: color-mix(in srgb, var(--color-elevated) 72%, var(--color-surface)); font-size: 13px; }
  .msg p { margin: 4px 0 0; line-height: 1.45; }
  .from { display: flex; align-items: center; gap: 6px; min-width: 0; color: var(--color-text-3); font-size: 0.75rem; }
  .val { display: inline-flex; flex: none; align-items: center; gap: 6px; color: var(--color-text); font-size: 0.75rem; font-weight: 600; white-space: nowrap; }
  .quota-bar { display: flex; height: 7px; margin-top: 7px; overflow: hidden; border-radius: 999px; background: color-mix(in srgb, var(--color-border) 32%, transparent); }
  .quota-bar i { display: block; height: 100%; min-width: 0; border-radius: 999px; }
  .mgrp { margin: 0; padding: 0 2px; color: var(--color-text-3); font-size: 0.75rem; font-weight: 680; letter-spacing: 0.085em; text-transform: uppercase; }
  .sessions > li + li { border-top: 1px solid color-mix(in srgb, var(--color-border) 28%, transparent); }
  .srow { display: flex; flex: 1; align-items: center; gap: 10px; min-width: 0; padding: 5px 4px; border-radius: var(--radius-sm); font-size: 13px; text-align: left; }
  .srow:hover { background: var(--color-hover); }
  .srow:focus-visible { outline: none; box-shadow: var(--focus-ring); }
  .helpers { margin-left: 14px; }
  .helpers > li { position: relative; padding-left: 16px; }
  .helpers > li::before { content: ""; position: absolute; left: 3px; top: -6px; width: 10px; height: 22px; border-left: 1px solid var(--color-field-border); border-bottom: 1px solid var(--color-field-border); border-bottom-left-radius: 6px; }
</style>

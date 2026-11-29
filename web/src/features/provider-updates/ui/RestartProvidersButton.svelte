<script lang="ts">
  import { untrack } from 'svelte';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { sessionDirectoryStore } from '@/entities/session';
  import { backendClockStore, createAbortScope } from '@/shared/lib';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import {
    checkForProviderUpdates,
    restartProviders,
    restartReconnectStep,
    sessionsEndedByRestart,
    startRestartCountdown,
    stepRestartCountdown,
    type ProviderUpdateState,
    type RestartCountdown,
    type RestartReconnect
  } from '../model/providerUpdateStore.svelte';

  // Stays mounted while its owner shows provider updates, so the re-check
  // after a restart still runs once the Restart button itself has gone.
  let { updateState, profileId }: { updateState: ProviderUpdateState; profileId?: string } = $props();
  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  const machine = $derived(profileId ? machineDirectoryStore.getByName(profileId) : null);
  const machineName = $derived(machine?.name ?? profileId ?? 'the remote machine');

  // A remote restart ends the sessions running there, so it warns and counts down first.
  let countdown = $state<RestartCountdown | null>(null);
  const endingSessions = $derived(
    profileId ? sessionsEndedByRestart(sessionDirectoryStore.list, profileId) : []
  );

  function requestRestart(): void {
    if (!profileId || endingSessions.length === 0) void restartProviders(updateState, profileId);
    else countdown = startRestartCountdown(backendClockStore.nowMs);
  }

  function stepCountdown(event: 'tick' | 'cancel' | 'restart-now'): void {
    if (!countdown) return;
    const next = stepRestartCountdown(countdown, event, backendClockStore.nowMs);
    countdown = next.phase === 'counting' ? next : null;
    if (next.phase === 'finished') void restartProviders(updateState, profileId);
  }

  // Driven by backend 1 Hz `clock` topic (`backendClockStore.nowMs`) — zero timers.
  $effect(() => {
    const now = backendClockStore.nowMs;
    if (!countdown || countdown.phase !== 'counting') return;
    untrack(() => {
      const next = stepRestartCountdown(countdown!, 'tick', now);
      if (next.phase !== countdown!.phase || next.remaining !== countdown!.remaining) {
        countdown = next.phase === 'counting' ? next : null;
        if (next.phase === 'finished') void restartProviders(updateState, profileId);
      }
    });
  });

  // After a restart, re-check once the connection drops and returns.
  let reconnect: RestartReconnect = 'waiting-for-drop';
  $effect(() => {
    if (!profileId || updateState.phase !== 'reconnecting') {
      reconnect = 'waiting-for-drop';
      return;
    }
    const connected = Boolean(machine && isMachineConnected(machine));
    reconnect = restartReconnectStep(reconnect, connected);
    if (reconnect === 'recheck') {
      void checkForProviderUpdates(scope.next(), updateState, profileId);
    }
  });
</script>

{#if updateState.status?.restartRequired}
  <Button
    variant="secondary"
    size="sm"
    disabled={updateState.phase === 'installing'}
    onclick={requestRestart}
  >
    {profileId ? 'Restart remote server' : 'Restart Assembly'}
  </Button>
{/if}

<AlertDialog.Root
  open={countdown !== null}
  onOpenChange={(open) => {
    if (!open) stepCountdown('cancel');
  }}
>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Restart the remote server on {machineName}?</AlertDialog.Title>
      <AlertDialog.Description>
        Restarting ends these sessions running on {machineName}. Restarting in {countdown?.remaining ?? 0} seconds.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <ul class="m-0 flex list-disc flex-col gap-1 pl-5 text-[13px]">
      {#each endingSessions as title, index (index)}
        <li class="break-words">{title}</li>
      {/each}
    </ul>
    <AlertDialog.Footer>
      <AlertDialog.Cancel size="sm">Cancel</AlertDialog.Cancel>
      <AlertDialog.Action size="sm" variant="destructive" onclick={() => stepCountdown('restart-now')}>
        Restart now
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

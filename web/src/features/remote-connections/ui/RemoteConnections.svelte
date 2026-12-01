<!--
  RemoteConnections.svelte — Clean Settings → Connections surface:
  This Mac (phone pairing) + streamlined Saved Machines (`Name · status · Connect switch · ⋯ menu`)
  paired with the auto-SSH ⌘1..⌘9 AddMachineModal.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ArrowDownToLine from '@lucide/svelte/icons/arrow-down-to-line';
  import Laptop from '@lucide/svelte/icons/laptop';
  import MoreHorizontal from '@lucide/svelte/icons/more-horizontal';
  import Pencil from '@lucide/svelte/icons/pencil';
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import Smartphone from '@lucide/svelte/icons/smartphone';
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import {
    cancelMachineUpdates,
    checkMachineUpdates,
    connectMachine,
    disconnectMachine,
    installMachineUpdate,
    isSocketAbort,
    removeMachine,
    startMachineUpdates
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { addMachineModalStore } from '../model/addMachineModalStore.svelte';
  import {
    canInstallRemoteBackend,
    hasRemoteUpdatesBehind,
    presentMachineStatus,
    remoteUpdateButtonLabel
  } from '../model/remoteMachineEdits';
  import type { PhoneTarget } from '../model/phonePairing';
  import PairPhonePanel from './PairPhonePanel.svelte';

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let openMenuFor = $state<string | null>(null);
  let confirmingRemove = $state<string | null>(null);
  let busyKey = $state<string | null>(null);
  let statusNotice = $state<{ about: string | null; text: string } | null>(null);
  let errorNotice = $state<{ about: string | null; text: string } | null>(null);
  let pairingTarget = $state<PhoneTarget | null>(null);

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );
  const connectedRemotes = $derived(remoteMachines.filter(isMachineConnected));
  const phoneTargets = $derived<PhoneTarget[]>([
    ...connectedRemotes.map((machine) => ({ name: machine.name, machine: machine.name })),
    { name: 'This Mac' }
  ]);
  const defaultPhoneTarget = $derived<PhoneTarget>(phoneTargets[0] ?? { name: 'This Mac' });
  const isBusy = $derived(busyKey !== null);

  async function runRowAction(
    key: string,
    machineName: string,
    action: (signal: AbortSignal) => Promise<void>,
    successMessage: string,
    failurePrefix: string
  ): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = key;
    statusNotice = null;
    errorNotice = null;
    try {
      await action(signal);
      if (signal.aborted) return;
      statusNotice = { about: machineName, text: successMessage };
    } catch (err) {
      if (signal.aborted || isSocketAbort(err)) return;
      errorNotice = { about: machineName, text: `${failurePrefix}: ${presentError(err).summary}` };
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleToggleConnect(machineName: string, next: boolean): Promise<void> {
    if (next) {
      await runRowAction(
        `connect:${machineName}`,
        machineName,
        async (signal) => {
          const result = await connectMachine(machineName, { signal });
          if (!isMachineConnected(result) && result.reason) {
            throw new Error(result.reason);
          }
        },
        `Connected to ${machineName}.`,
        `Couldn't connect to ${machineName}`
      );
    } else {
      await runRowAction(
        `disconnect:${machineName}`,
        machineName,
        async (signal) => {
          await disconnectMachine(machineName, { signal });
        },
        `Disconnected from ${machineName}. Cached sessions remain readable offline.`,
        `Couldn't disconnect ${machineName}`
      );
    }
  }

  async function handleCheckUpdates(machineName: string): Promise<void> {
    openMenuFor = null;
    await runRowAction(
      `check:${machineName}`,
      machineName,
      async (signal) => {
        await checkMachineUpdates(machineName, { signal });
      },
      `Checked updates on ${machineName}.`,
      `Couldn't check updates on ${machineName}`
    );
  }

  async function handleInstall(machineName: string): Promise<void> {
    openMenuFor = null;
    await runRowAction(
      `install:${machineName}`,
      machineName,
      async (signal) => {
        await installMachineUpdate(machineName, { signal });
      },
      `Started installing Assembly on ${machineName}.`,
      `Couldn't install Assembly on ${machineName}`
    );
  }

  async function handleUpdateBehind(machineName: string): Promise<void> {
    openMenuFor = null;
    await runRowAction(
      `update:${machineName}`,
      machineName,
      async (signal) => {
        await startMachineUpdates({ machine: machineName, signal });
      },
      `Started updating ${machineName}.`,
      `Couldn't update ${machineName}`
    );
  }

  async function handleCancelUpdate(machineName: string): Promise<void> {
    await runRowAction(
      `cancel-update:${machineName}`,
      machineName,
      async (signal) => {
        await cancelMachineUpdates({ signal });
      },
      `Cancelled update on ${machineName}.`,
      `Couldn't cancel update`
    );
  }

  async function handleConfirmRemove(machineName: string): Promise<void> {
    await runRowAction(
      `remove:${machineName}`,
      machineName,
      async (signal) => {
        await removeMachine(machineName, { signal });
        confirmingRemove = null;
      },
      `Removed ${machineName} and cleared its local cached history.`,
      `Couldn't remove ${machineName}`
    );
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (openMenuFor && event.key === 'Escape') {
      openMenuFor = null;
    }
  }}
  onpointerdown={() => {
    if (openMenuFor) openMenuFor = null;
  }}
/>

<div class="flex flex-col divide-y divide-border/70" data-testid="remote-connections-panel">
  <!-- This Mac -->
  <div class="flex flex-wrap items-center justify-between gap-2 p-4" data-testid="local-machine-row">
    <div class="flex min-w-0 flex-1 items-center gap-3">
      <span class="bg-secondary inline-flex size-8 shrink-0 items-center justify-center rounded-lg">
        <Laptop class="size-4 text-[var(--color-text-2)]" aria-hidden="true" />
      </span>
      <div class="flex min-w-0 flex-col gap-0.5">
        <div class="flex items-center gap-2">
          <h4 class="text-[13.5px] font-semibold">This Mac</h4>
          <Chip tone="good">Local</Chip>
        </div>
        <p class="text-muted-foreground text-[12px]">
          Local projects, terminals, and AI sessions run directly on this computer.
        </p>
      </div>
    </div>
  </div>

  <!-- Standalone Phone connection -->
  <div class="flex flex-wrap items-center justify-between gap-2 p-4" data-testid="phone-connection-row">
    <div class="flex min-w-0 flex-1 items-center gap-3">
      <span class="bg-secondary inline-flex size-8 shrink-0 items-center justify-center rounded-lg">
        <Smartphone class="size-4 text-[var(--color-text-2)]" aria-hidden="true" />
      </span>
      <div class="flex min-w-0 flex-col gap-0.5">
        <div class="flex items-center gap-2">
          <h4 class="text-[13.5px] font-semibold">Phone</h4>
          <Chip tone="neutral">
            {connectedRemotes.length > 0 ? `Routes via ${defaultPhoneTarget.name}` : 'Routes via This Mac'}
          </Chip>
        </div>
        <p class="text-muted-foreground text-[12px]">
          Stay connected to builds and answer prompts on mobile. Pairs with your remote host when available so remote sessions keep running even if your Mac sleeps.
        </p>
      </div>
    </div>
    <Button
      variant="secondary"
      size="sm"
      disabled={isBusy}
      data-testid="pair-phone-local"
      onclick={() => (pairingTarget = defaultPhoneTarget)}
    >
      <Smartphone class="size-3.5" aria-hidden="true" />Pair phone
    </Button>
  </div>

  <!-- Saved remote computers -->
  <div class="flex flex-col gap-3 p-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-col gap-0.5">
        <h4 class="text-[13.5px] font-semibold">Remote computers</h4>
        <p class="text-muted-foreground text-[12px]">
          Connect over SSH—enabled providers stay ready automatically across your machines.
        </p>
      </div>
      <Button
        variant="default"
        size="sm"
        disabled={isBusy}
        data-testid="add-remote-machine-btn"
        onclick={() => addMachineModalStore.open()}
      >
        <Plus class="size-3.5" aria-hidden="true" />Add remote
      </Button>
    </div>

    {#if remoteMachines.length === 0}
      <EmptyState
        title="No remote computers added"
        body="Click Add remote to pick an existing host from your SSH config with one keystroke."
        class="py-4"
      />
    {:else}
      <div class="flex flex-col gap-2.5">
        {#each remoteMachines as machine (machine.name)}
          {@const connected = isMachineConnected(machine)}
          {@const status = presentMachineStatus(machine)}
          {@const installable = canInstallRemoteBackend(machine)}
          {@const behind = hasRemoteUpdatesBehind(machine)}
          {@const rowBusy = busyKey?.endsWith(`:${machine.name}`) ?? false}
          <div
            class="border-border/70 bg-secondary/30 flex flex-col gap-2.5 rounded-xl border px-3.5 py-3"
            data-testid={`remote-machine-${machine.name}`}
          >
            <div class="flex items-center justify-between gap-3">
              <div class="flex min-w-0 flex-1 items-center gap-2.5">
                <span class="bg-background/60 inline-flex size-8 shrink-0 items-center justify-center rounded-lg">
                  <Server class="size-4 text-[var(--color-text-2)]" aria-hidden="true" />
                </span>
                <div class="flex min-w-0 flex-col gap-0.5">
                  <div class="flex items-center gap-2">
                    <span class="truncate text-[13.5px] font-semibold">{machine.name}</span>
                    <Chip tone={status.tone}>{status.chipLabel}</Chip>
                  </div>
                  <p class="text-muted-foreground truncate text-[12px]">{status.detailLine}</p>
                </div>
              </div>

              <div class="flex shrink-0 items-center gap-2">
                {#if installable}
                  <Button
                    variant="default"
                    size="xs"
                    disabled={isBusy || machine.updating}
                    onclick={() => void handleInstall(machine.name)}
                  >
                    <ArrowDownToLine class="size-3" aria-hidden="true" />
                    {machine.updating ? 'Installing…' : 'Install Assembly'}
                  </Button>
                {:else if behind}
                  <Button
                    variant="default"
                    size="xs"
                    disabled={isBusy || machine.updating}
                    onclick={() => void handleUpdateBehind(machine.name)}
                  >
                    <ArrowDownToLine class="size-3" aria-hidden="true" />
                    {machine.updating ? 'Updating…' : remoteUpdateButtonLabel(machine)}
                  </Button>
                {/if}

                {#if machine.updating && machine.updateCancellable}
                  <Button
                    variant="ghost"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => void handleCancelUpdate(machine.name)}
                  >
                    Cancel
                  </Button>
                {/if}

                <Switch
                  checked={connected}
                  disabled={rowBusy}
                  aria-label={`${connected ? 'Disconnect' : 'Connect'} ${machine.name}`}
                  onCheckedChange={(next) => void handleToggleConnect(machine.name, next)}
                />

                <!-- Overflow ⋯ menu -->
                <div class="relative" role="group" onpointerdown={(event) => event.stopPropagation()}>
                  <button
                    type="button"
                    class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-7 items-center justify-center rounded-lg transition-colors"
                    aria-label={`More actions for ${machine.name}`}
                    aria-expanded={openMenuFor === machine.name}
                    onclick={() => (openMenuFor = openMenuFor === machine.name ? null : machine.name)}
                  >
                    <MoreHorizontal class="size-4" aria-hidden="true" />
                  </button>

                  {#if openMenuFor === machine.name}
                    <div
                      class="border-border bg-popover absolute right-0 top-[calc(100%+4px)] z-50 flex min-w-[172px] flex-col gap-0.5 rounded-lg border p-1 shadow-lg"
                      role="menu"
                    >
                      <button
                        type="button"
                        role="menuitem"
                        class="hover:bg-accent flex items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-[12px]"
                        disabled={isBusy || machine.updating}
                        onclick={() => void handleCheckUpdates(machine.name)}
                      >
                        <RefreshCw class="size-3.5" aria-hidden="true" />Check remote updates
                      </button>
                      <button
                        type="button"
                        role="menuitem"
                        class="hover:bg-accent flex items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-[12px]"
                        onclick={() => {
                          openMenuFor = null;
                          addMachineModalStore.open(machine.name);
                        }}
                      >
                        <Pencil class="size-3.5" aria-hidden="true" />Edit connection
                      </button>
                      <div class="bg-border/70 my-1 h-px"></div>
                      <button
                        type="button"
                        role="menuitem"
                        class="text-destructive hover:bg-destructive/15 flex items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-[12px]"
                        onclick={() => {
                          openMenuFor = null;
                          confirmingRemove = confirmingRemove === machine.name ? null : machine.name;
                          errorNotice = null;
                        }}
                      >
                        <Trash2 class="size-3.5" aria-hidden="true" />Remove
                      </button>
                    </div>
                  {/if}
                </div>
              </div>
            </div>

            {#if machine.updating && typeof machine.updatePercent === 'number'}
              <div class="bg-secondary h-1.5 w-full overflow-hidden rounded-full">
                <div
                  class="bg-primary h-full rounded-full transition-[width] duration-150"
                  style:width={`${Math.max(0, Math.min(100, machine.updatePercent))}%`}
                ></div>
              </div>
            {/if}
            {#if machine.updateNote || machine.restartNote}
              <p class="text-[12px] text-[var(--color-text-2)]">
                {machine.updateNote ?? machine.restartNote}
              </p>
            {/if}

            {#if confirmingRemove === machine.name}
              <div
                class="border-destructive/40 bg-destructive/10 flex flex-col gap-2 rounded-md border p-2.5"
                role="alert"
              >
                <p class="text-[12px] font-medium">Remove {machine.name}?</p>
                <p class="text-muted-foreground text-[12px] leading-[1.4]">
                  Assembly will forget this connection and clear its local cached history. The remote
                  computer itself is untouched.
                </p>
                <div class="flex items-center justify-end gap-2">
                  <Button
                    variant="ghost"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => (confirmingRemove = null)}
                  >
                    Cancel
                  </Button>
                  <Button
                    variant="destructive"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => void handleConfirmRemove(machine.name)}
                  >
                    {#if rowBusy && busyKey === `remove:${machine.name}`}
                      <WorkingSpinner size={12} />Removing…
                    {:else}
                      Remove computer
                    {/if}
                  </Button>
                </div>
              </div>
            {/if}

            {#if statusNotice?.about === machine.name}
              <p class="text-muted-foreground text-[12px]" role="status">{statusNotice.text}</p>
            {/if}
            {#if errorNotice?.about === machine.name}
              <p class="text-destructive text-[12px]" role="alert">{errorNotice.text}</p>
            {/if}
          </div>
        {/each}
      </div>
    {/if}
  </div>
</div>

<PairPhonePanel
  target={pairingTarget}
  targets={phoneTargets}
  onSelectTarget={(next) => (pairingTarget = next)}
  onClose={() => (pairingTarget = null)}
/>

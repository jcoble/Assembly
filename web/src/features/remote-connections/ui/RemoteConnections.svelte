<!--
  RemoteConnections.svelte — Clean Settings → Connections surface:
  Local computer (phone pairing) + streamlined Saved Machines (`Name · status · Connect switch · ⋯ menu`)
  paired with the auto-SSH ⌘1..⌘9 AddMachineModal and Tier 3 RemoteUninstallModal.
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
  import Unplug from '@lucide/svelte/icons/unplug';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { providerOpsStore } from '@/entities/provider';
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
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { addMachineModalStore } from '../model/addMachineModalStore.svelte';
  import {
    canInstallRemoteBackend,
    hasRemoteUpdatesBehind,
    presentMachineStatus,
    remoteUpdateButtonLabel,
    shouldClearMachineStatusNotice,
    type MachineStatusNotice,
    type MachineUpdateSnapshot
  } from '../model/remoteMachineEdits';
  import type { PhoneTarget } from '../model/phonePairing';
  import PairPhonePanel from './PairPhonePanel.svelte';
  import RemoteUninstallModal from './RemoteUninstallModal.svelte';
  import ResetUnrecognizedInstallModal from './ResetUnrecognizedInstallModal.svelte';

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let confirmingRemove = $state<string | null>(null);
  let confirmingResetUnrecognized = $state<string | null>(null);
  let uninstallingMachine = $state<string | null>(null);
  let busyKey = $state<string | null>(null);
  let statusNotice = $state<MachineStatusNotice | null>(null);
  let errorNotice = $state<{ about: string | null; text: string } | null>(null);
  let pairingTarget = $state<PhoneTarget | null>(null);
  let previousMachineUpdateState = new Map<string, MachineUpdateSnapshot>();

  const localLabel = $derived(providerOpsStore.localMachineLabel);
  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );
  const connectedRemotes = $derived(remoteMachines.filter(isMachineConnected));
  const phoneTargets = $derived<PhoneTarget[]>([
    ...connectedRemotes.map((machine) => ({ name: machine.name, machine: machine.name })),
    { name: localLabel }
  ]);
  const defaultPhoneTarget = $derived<PhoneTarget>(phoneTargets[0] ?? { name: localLabel });
  const isBusy = $derived(busyKey !== null);

  // Clear stale "Started installing/updating" notices as soon as backend progress/failure/completion arrives.
  $effect(() => {
    const notice = statusNotice;
    const nextMap = new Map<string, MachineUpdateSnapshot>();
    for (const machine of remoteMachines) {
      const prev = previousMachineUpdateState.get(machine.name);
      nextMap.set(machine.name, {
        updating: Boolean(machine.updating),
        updateNote: machine.updateNote ?? null
      });
      if (shouldClearMachineStatusNotice(notice, machine, prev)) {
        untrack(() => {
          if (statusNotice?.about === machine.name) {
            statusNotice = null;
          }
        });
      }
    }
    previousMachineUpdateState = nextMap;
  });

  async function runRowAction(
    key: string,
    machineName: string,
    action: (signal: AbortSignal) => Promise<void>,
    successMessage: string,
    failurePrefix: string,
    noticeKind: 'info' | 'install_started' | 'update_started' = 'info'
  ): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = key;
    statusNotice = null;
    errorNotice = null;
    try {
      await action(signal);
      if (signal.aborted) return;
      statusNotice = { about: machineName, text: successMessage, kind: noticeKind };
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
          if (!isMachineConnected(result)) {
            if (result.reasonCode === 'host_not_installed') {
              throw new Error(`Assembly isn't installed on ${machineName} yet — click Install Assembly.`);
            }
            if (result.reason) {
              throw new Error(result.reason);
            }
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

  async function handleInstall(machineName: string, resetUnrecognized = false): Promise<void> {
    await runRowAction(
      `install:${machineName}`,
      machineName,
      async (signal) => {
        try {
          await installMachineUpdate(machineName, { resetUnrecognized, signal });
        } finally {
          confirmingResetUnrecognized = null;
        }
      },
      resetUnrecognized
        ? `Wiping ~/assembly-host and reinstalling Assembly on ${machineName}…`
        : `Started installing Assembly on ${machineName}.`,
      `Couldn't install Assembly on ${machineName}`,
      'install_started'
    );
  }

  async function handleUpdateBehind(machineName: string): Promise<void> {
    await runRowAction(
      `update:${machineName}`,
      machineName,
      async (signal) => {
        await startMachineUpdates({ machine: machineName, signal });
      },
      `Started updating ${machineName}.`,
      `Couldn't update ${machineName}`,
      'update_started'
    );
  }

  async function handleCancelUpdate(machineName: string): Promise<void> {
    await runRowAction(
      `cancel-update:${machineName}`,
      machineName,
      async (signal) => {
        await cancelMachineUpdates({ machine: machineName, signal });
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

<div class="flex flex-col divide-y divide-border/70" data-testid="remote-connections-panel">
  <!-- Local computer -->
  <div class="flex flex-wrap items-center justify-between gap-2 p-4" data-testid="local-machine-row">
    <div class="flex min-w-0 flex-1 items-center gap-3">
      <span class="bg-secondary inline-flex size-8 shrink-0 items-center justify-center rounded-lg">
        <Laptop class="size-4 text-[var(--color-text-2)]" aria-hidden="true" />
      </span>
      <div class="flex min-w-0 flex-col gap-0.5">
        <div class="flex items-center gap-2">
          <h4 class="text-[13.5px] font-semibold">{localLabel}</h4>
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
            {connectedRemotes.length > 0 ? `Routes via ${defaultPhoneTarget.name}` : `Routes via ${localLabel}`}
          </Chip>
        </div>
        <p class="text-muted-foreground text-[12px]">
          Stay connected to builds and answer prompts on mobile. Pairs with your remote host when available so remote sessions keep running even if your computer sleeps.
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

                <!-- Overflow ⋯ menu (consistent across connected & offline remotes) -->
                <DropdownMenu.Root>
                  <DropdownMenu.Trigger
                    class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-7 items-center justify-center rounded-lg transition-colors"
                    aria-label={`More actions for ${machine.name}`}
                    data-testid={`remote-more-btn-${machine.name}`}
                  >
                    <MoreHorizontal class="size-4" aria-hidden="true" />
                  </DropdownMenu.Trigger>
                  <DropdownMenu.Content align="end" class="w-auto min-w-[230px]">
                    {#if connected}
                      <DropdownMenu.Item
                        disabled={isBusy || machine.updating}
                        onSelect={() => void handleCheckUpdates(machine.name)}
                      >
                        <RefreshCw class="size-3.5" aria-hidden="true" />Check for updates
                      </DropdownMenu.Item>
                    {:else}
                      <DropdownMenu.Item
                        disabled={isBusy || machine.updating}
                        onSelect={() => void handleToggleConnect(machine.name, true)}
                      >
                        <RefreshCw class="size-3.5" aria-hidden="true" />Check connection
                      </DropdownMenu.Item>
                    {/if}
                    <DropdownMenu.Item onSelect={() => addMachineModalStore.open(machine.name)}>
                      <Pencil class="size-3.5" aria-hidden="true" />Edit connection
                    </DropdownMenu.Item>
                    {#if connected}
                      <DropdownMenu.Item
                        disabled={isBusy}
                        onSelect={() => void handleToggleConnect(machine.name, false)}
                      >
                        <Unplug class="size-3.5" aria-hidden="true" />Disconnect
                      </DropdownMenu.Item>
                    {/if}
                    <DropdownMenu.Separator />
                    <DropdownMenu.Item
                      variant="destructive"
                      onSelect={() => {
                        errorNotice = null;
                        uninstallingMachine = machine.name;
                      }}
                    >
                      <Trash2 class="size-3.5" aria-hidden="true" />Uninstall Assembly from Remote…
                    </DropdownMenu.Item>
                    <DropdownMenu.Item
                      onSelect={() => {
                        confirmingRemove = confirmingRemove === machine.name ? null : machine.name;
                        errorNotice = null;
                      }}
                    >
                      <Trash2 class="size-3.5" aria-hidden="true" />Remove machine from list only
                    </DropdownMenu.Item>
                  </DropdownMenu.Content>
                </DropdownMenu.Root>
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
              <div class="flex flex-wrap items-center justify-between gap-2">
                <p
                  class="text-[12px] {machine.updateErrorReason
                    ? 'text-destructive'
                    : 'text-[var(--color-text-2)]'}"
                >
                  {machine.updateNote ?? machine.restartNote}
                </p>
                {#if !machine.updating && machine.updateErrorReason === 'install_unrecognized'}
                  <Button
                    variant="destructive"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => (confirmingResetUnrecognized = machine.name)}
                    data-testid={`wipe-reinstall-btn-${machine.name}`}
                  >
                    Wipe ~/assembly-host &amp; Reinstall…
                  </Button>
                {/if}
              </div>
            {/if}

            {#if confirmingRemove === machine.name}
              <div
                class="border-destructive/40 bg-destructive/10 flex flex-col gap-2 rounded-md border p-2.5"
                role="alert"
              >
                <p class="text-[12px] font-medium">Remove {machine.name} from Assembly list?</p>
                <p class="text-muted-foreground text-[12px] leading-[1.4]">
                  Assembly will forget this connection locally and clear its local cached history. The remote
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
    {#if statusNotice && statusNotice.about && !remoteMachines.some((m) => m.name === statusNotice?.about)}
      <p class="text-muted-foreground text-[12px]" role="status">{statusNotice.text}</p>
    {/if}
  </div>
</div>

<PairPhonePanel
  target={pairingTarget}
  targets={phoneTargets}
  onSelectTarget={(next) => (pairingTarget = next)}
  onClose={() => (pairingTarget = null)}
/>

<RemoteUninstallModal
  machineName={uninstallingMachine}
  onClose={() => (uninstallingMachine = null)}
  onCompleted={(summary) => {
    statusNotice = { about: uninstallingMachine, text: summary, kind: 'info' };
  }}
/>

<ResetUnrecognizedInstallModal
  machineName={confirmingResetUnrecognized}
  busy={isBusy}
  onCancel={() => (confirmingResetUnrecognized = null)}
  onConfirm={() => {
    if (confirmingResetUnrecognized) {
      void handleInstall(confirmingResetUnrecognized, true);
    }
  }}
/>

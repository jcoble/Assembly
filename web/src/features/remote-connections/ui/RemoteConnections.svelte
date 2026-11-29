<script lang="ts">
  /**
   * Remote Connections panel mounted inside Settings → Connections (`{@render remoteConnections()}`).
   * Backed directly by `.NET` `machines` topic + `machines/set|connect|disconnect|remove` and
   * `updates/check|install|cancel`. Disconnecting preserves cached history in local SQLite; only
   * Remove purges cached history.
   */
  import { untrack, type Snippet } from 'svelte';
  import { isMachineConnected, machineDirectoryStore, type MachineSummary } from '@/entities/machine';
  import {
    cancelMachineUpdates,
    checkMachineUpdates,
    connectMachine,
    disconnectMachine,
    installMachineUpdate,
    isSocketAbort,
    removeMachine,
    saveMachine
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    buildSaveMachineArgs,
    canInstallRemoteBackend,
    DEFAULT_REMOTE_PORT,
    DEFAULT_REMOTE_TOKEN_FILE,
    hasRemoteUpdatesBehind,
    presentMachineStatus,
    type RemoteMachineDraft
  } from '../model/remoteMachineEdits';
  import type { PhoneTarget } from '../model/phonePairing';
  import PairPhonePanel from './PairPhonePanel.svelte';

  interface Props {
    /** Optional per-machine provider adapter update control composed from the app layer. */
    remoteProviders?: Snippet<[machineName: string]>;
  }

  let { remoteProviders }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  const emptyDraft = (): RemoteMachineDraft => ({
    name: '',
    ssh: '',
    port: '',
    tokenFile: ''
  });

  let draft = $state<RemoteMachineDraft>(emptyDraft());
  let editingName = $state<string | null>(null);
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
  const savedNames = $derived(remoteMachines.map((machine) => machine.name));
  const isBusy = $derived(busyKey !== null);

  function startEdit(machine: MachineSummary): void {
    editingName = machine.name;
    confirmingRemove = null;
    statusNotice = null;
    errorNotice = null;
    draft = {
      name: machine.name,
      ssh: machine.ssh ?? '',
      port: machine.port ? String(machine.port) : '',
      tokenFile: machine.tokenFile ?? ''
    };
  }

  function cancelEdit(): void {
    editingName = null;
    draft = emptyDraft();
    errorNotice = null;
  }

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

  async function handleConnect(machineName: string): Promise<void> {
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
      `Couldn’t connect to ${machineName}`
    );
  }

  async function handleDisconnect(machineName: string): Promise<void> {
    await runRowAction(
      `disconnect:${machineName}`,
      machineName,
      async (signal) => {
        await disconnectMachine(machineName, { signal });
      },
      `Disconnected from ${machineName}. Cached sessions remain readable offline.`,
      `Couldn’t disconnect ${machineName}`
    );
  }

  async function handleCheckUpdates(machineName: string): Promise<void> {
    await runRowAction(
      `check:${machineName}`,
      machineName,
      async (signal) => {
        await checkMachineUpdates(machineName, { signal });
      },
      `Checked updates on ${machineName}.`,
      `Couldn’t check updates on ${machineName}`
    );
  }

  async function handleInstall(machineName: string): Promise<void> {
    await runRowAction(
      `install:${machineName}`,
      machineName,
      async (signal) => {
        await installMachineUpdate(machineName, { signal });
      },
      `Started installation on ${machineName}.`,
      `Couldn’t install on ${machineName}`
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
      `Couldn’t cancel update`
    );
  }

  async function handleConfirmRemove(machineName: string): Promise<void> {
    await runRowAction(
      `remove:${machineName}`,
      machineName,
      async (signal) => {
        await removeMachine(machineName, { signal });
        confirmingRemove = null;
        if (editingName === machineName) {
          editingName = null;
          draft = emptyDraft();
        }
      },
      `Removed ${machineName} and cleared its local cached history.`,
      `Couldn’t remove ${machineName}`
    );
  }

  async function handleSave(connectAfter: boolean): Promise<void> {
    if (busyKey !== null) return;
    statusNotice = null;
    errorNotice = null;
    const validated = buildSaveMachineArgs(draft, savedNames, editingName);
    if (!validated.ok) {
      errorNotice = { about: null, text: validated.error };
      return;
    }

    const key = connectAfter ? 'form:save-connect' : 'form:save';
    const signal = scope.next();
    busyKey = key;
    const savedName = validated.args.name;
    try {
      await saveMachine(validated.args, { signal });
      if (signal.aborted) return;
      editingName = null;
      draft = emptyDraft();
      if (connectAfter) {
        statusNotice = { about: null, text: `Saved ${savedName}. Connecting…` };
        const result = await connectMachine(savedName, { signal });
        if (signal.aborted) return;
        if (!isMachineConnected(result) && result.reason) {
          errorNotice = {
            about: savedName,
            text: `Saved ${savedName}, but couldn’t connect yet: ${result.reason}`
          };
          statusNotice = null;
        } else {
          statusNotice = { about: savedName, text: `Saved and connected to ${savedName}.` };
        }
      } else {
        statusNotice = { about: null, text: `Saved ${savedName}.` };
      }
    } catch (err) {
      if (signal.aborted || isSocketAbort(err)) return;
      errorNotice = { about: null, text: `Not saved: ${presentError(err).summary}` };
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }
</script>

<div class="flex flex-col divide-y divide-border/70" data-testid="remote-connections-panel">
  <!-- This machine (local phone pairing) -->
  <div class="flex flex-wrap items-center justify-between gap-2 p-4" data-testid="local-machine-phone">
    <div class="flex min-w-0 flex-1 flex-col gap-0.5">
      <div class="flex items-center gap-2">
        <h4 class="text-[13px] font-semibold">This machine</h4>
        <Chip tone="good">Local</Chip>
      </div>
      <p class="text-muted-foreground text-[12px]">
        Pair a phone with the Assembly backend running on this machine when its phone listener is enabled.
      </p>
    </div>
    <Button
      variant="secondary"
      size="xs"
      disabled={isBusy}
      data-testid="pair-phone-local"
      onclick={() => (pairingTarget = { name: 'This machine' })}
    >
      Pair phone
    </Button>
  </div>

  <!-- Saved remote machines -->
  <div class="flex flex-col gap-3 p-4">
    <div class="flex flex-col gap-0.5">
      <h4 class="text-[13px] font-semibold">Saved machines</h4>
      <p class="text-muted-foreground text-[12px]">
        Connect over SSH to work on remote sessions. Disconnecting keeps cached sessions readable offline;
        removing a machine deletes its local cache.
      </p>
    </div>

    {#if remoteMachines.length === 0}
      <EmptyState
        title="No remote machines saved"
        body="Add a remote machine below with its SSH destination (for example workbox-test or user@host)."
        class="py-3"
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
            class="border-border/70 bg-secondary/35 flex flex-col gap-2.5 rounded-lg border p-3"
            data-testid={`remote-machine-${machine.name}`}
          >
            <div class="flex flex-wrap items-start justify-between gap-2">
              <div class="flex min-w-0 flex-1 flex-col gap-0.5">
                <div class="flex items-center gap-2">
                  <span class="truncate text-[13px] font-semibold">{machine.name}</span>
                  <Chip tone={status.tone}>{status.chipLabel}</Chip>
                </div>
                <p class="text-muted-foreground break-words text-[12px] leading-[1.4]">
                  {status.detailLine}
                </p>
              </div>

              <div class="flex flex-wrap items-center justify-end gap-1.5">
                {#if connected}
                  <Button
                    variant="secondary"
                    size="xs"
                    disabled={isBusy}
                    data-testid={`pair-phone-${machine.name}`}
                    onclick={() => (pairingTarget = { name: machine.name, machine: machine.name })}
                  >
                    Pair phone
                  </Button>
                  <Button
                    variant="secondary"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => void handleDisconnect(machine.name)}
                  >
                    {#if busyKey === `disconnect:${machine.name}`}
                      <WorkingSpinner size={12} />Disconnecting…
                    {:else}
                      Disconnect
                    {/if}
                  </Button>
                {:else}
                  <Button
                    variant="secondary"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => void handleConnect(machine.name)}
                  >
                    {#if busyKey === `connect:${machine.name}`}
                      <WorkingSpinner size={12} />Connecting…
                    {:else}
                      Connect
                    {/if}
                  </Button>
                {/if}

                <Button
                  variant="ghost"
                  size="xs"
                  disabled={isBusy || machine.updating}
                  onclick={() => void handleCheckUpdates(machine.name)}
                >
                  {#if busyKey === `check:${machine.name}`}
                    <WorkingSpinner size={12} />Checking…
                  {:else}
                    Check updates
                  {/if}
                </Button>

                {#if installable}
                  <Button
                    variant="default"
                    size="xs"
                    disabled={isBusy || machine.updating}
                    onclick={() => void handleInstall(machine.name)}
                  >
                    {machine.updating ? 'Installing…' : 'Install Assembly here'}
                  </Button>
                {:else if behind}
                  <Button
                    variant="default"
                    size="xs"
                    disabled={isBusy || machine.updating}
                    onclick={() => void handleInstall(machine.name)}
                  >
                    {machine.updating ? 'Updating…' : 'Update'}
                  </Button>
                {/if}

                {#if machine.updating && machine.updateCancellable}
                  <Button
                    variant="ghost"
                    size="xs"
                    disabled={isBusy}
                    onclick={() => void handleCancelUpdate(machine.name)}
                  >
                    Cancel update
                  </Button>
                {/if}

                <Button
                  variant="ghost"
                  size="xs"
                  disabled={isBusy || editingName === machine.name}
                  onclick={() => startEdit(machine)}
                >
                  Edit
                </Button>
                <Button
                  variant="ghost"
                  size="xs"
                  disabled={isBusy || editingName === machine.name}
                  onclick={() => {
                    confirmingRemove = confirmingRemove === machine.name ? null : machine.name;
                    errorNotice = null;
                  }}
                >
                  Remove
                </Button>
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

            {#if connected && remoteProviders}
              <div class="border-border/60 border-t pt-2">
                {@render remoteProviders(machine.name)}
              </div>
            {/if}

            {#if confirmingRemove === machine.name}
              <div
                class="border-destructive/40 bg-destructive/10 flex flex-col gap-2 rounded-md border p-2.5"
                role="alert"
              >
                <p class="text-[12px] font-medium">Remove {machine.name}?</p>
                <p class="text-muted-foreground text-[12px] leading-[1.4]">
                  Assembly will stop connecting to {machine.name}, forget how to reach it, and purge its
                  locally cached conversation history from this Mac. The remote host itself is untouched.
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
                      Remove machine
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

  <!-- Add / Edit remote machine form -->
  <form
    class="flex flex-col gap-3 p-4"
    onsubmit={(event) => {
      event.preventDefault();
      void handleSave(false);
    }}
  >
    <div class="flex items-center justify-between gap-2">
      <h4 class="text-[13px] font-semibold">
        {editingName ? `Edit ${editingName}` : 'Add a remote machine'}
      </h4>
      {#if editingName}
        <Button variant="ghost" size="xs" disabled={isBusy} onclick={cancelEdit}>Cancel</Button>
      {/if}
    </div>

    <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
      {#if !editingName}
        <label class="flex flex-col gap-1 text-[12px]">
          <span class="text-muted-foreground">Machine name</span>
          <Input
            bind:value={draft.name}
            placeholder="Workbox Test"
            autocomplete="off"
            disabled={isBusy}
          />
        </label>
      {/if}

      <label class="flex flex-col gap-1 text-[12px] {editingName ? 'sm:col-span-2' : ''}">
        <span class="text-muted-foreground">SSH destination</span>
        <Input
          bind:value={draft.ssh}
          placeholder="user@hostname or SSH alias (e.g. workbox-test)"
          autocomplete="off"
          disabled={isBusy}
        />
      </label>

      <label class="flex flex-col gap-1 text-[12px]">
        <span class="text-muted-foreground">Port (optional)</span>
        <Input
          bind:value={draft.port}
          placeholder={DEFAULT_REMOTE_PORT}
          autocomplete="off"
          disabled={isBusy}
        />
      </label>

      <label class="flex flex-col gap-1 text-[12px]">
        <span class="text-muted-foreground">Token file on remote (optional)</span>
        <Input
          bind:value={draft.tokenFile}
          placeholder={DEFAULT_REMOTE_TOKEN_FILE}
          autocomplete="off"
          disabled={isBusy}
        />
      </label>
    </div>

    <p class="text-muted-foreground text-[12px]">
      Port is the one Assembly listens on. Leave port or token file blank to use the defaults shown
      ({DEFAULT_REMOTE_PORT} and <code>{DEFAULT_REMOTE_TOKEN_FILE}</code>).
    </p>

    {#if statusNotice?.about === null}
      <p class="text-muted-foreground text-[12px]" role="status">{statusNotice.text}</p>
    {/if}
    {#if errorNotice?.about === null}
      <p class="text-destructive text-[12px]" role="alert">{errorNotice.text}</p>
    {/if}

    <div class="flex flex-wrap items-center justify-end gap-2">
      <Button type="submit" variant="secondary" size="sm" disabled={isBusy}>
        {#if busyKey === 'form:save'}
          <WorkingSpinner size={12} />Saving…
        {:else}
          {editingName ? 'Save' : 'Add machine'}
        {/if}
      </Button>
      <Button
        type="button"
        variant="default"
        size="sm"
        disabled={isBusy}
        onclick={() => void handleSave(true)}
      >
        {#if busyKey === 'form:save-connect'}
          <WorkingSpinner size={12} />Connecting…
        {:else}
          {editingName ? 'Save & connect' : 'Add & connect'}
        {/if}
      </Button>
    </div>
  </form>
</div>

<PairPhonePanel target={pairingTarget} onClose={() => (pairingTarget = null)} />

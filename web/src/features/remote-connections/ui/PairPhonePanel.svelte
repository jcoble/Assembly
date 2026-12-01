<script lang="ts">
  import { untrack } from 'svelte';
  import SmartphoneIcon from '@lucide/svelte/icons/smartphone';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    loadPhoneDevices,
    loadPhonePanel,
    removePhoneDevice,
    type PhonePanel,
    type PhoneTarget
  } from '../model/phonePairing';

  interface Props {
    target: PhoneTarget | null;
    targets?: readonly PhoneTarget[];
    onSelectTarget?: (next: PhoneTarget) => void;
    onClose: () => void;
  }

  let { target, targets = [], onSelectTarget = undefined, onClose }: Props = $props();
  let panel = $state<PhonePanel | null>(null);
  let error = $state('');
  let busyDeviceId = $state<string | null>(null);

  const scope = createAbortScope();
  const time = (ms: number) =>
    new Date(ms).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  const day = (ms: number) =>
    new Date(ms).toLocaleDateString([], { month: 'short', day: 'numeric' });

  async function load(active: PhoneTarget, signal: AbortSignal): Promise<void> {
    try {
      const next = await loadPhonePanel(active, signal);
      if (!signal.aborted && next) panel = next;
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) error = presentError(reason).summary;
    }
  }

  function newCode(): void {
    const active = target;
    if (!active) return;
    const signal = scope.next();
    error = '';
    // The backend replaces the old code immediately, so stop showing it while the new one loads.
    panel = null;
    void load(active, signal);
  }

  async function reloadDevices(signal: AbortSignal): Promise<void> {
    const active = target;
    if (!active) return;
    try {
      const devices = await loadPhoneDevices(active, signal);
      if (!signal.aborted && panel) panel = { ...panel, devices };
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) error = presentError(reason).summary;
    }
  }

  async function remove(deviceId: string): Promise<void> {
    const active = target;
    if (!active) return;
    const signal = scope.next();
    busyDeviceId = deviceId;
    error = '';
    try {
      await removePhoneDevice(active, deviceId, signal);
      if (!signal.aborted) await reloadDevices(signal);
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) error = presentError(reason).summary;
    } finally {
      if (busyDeviceId === deviceId) busyDeviceId = null;
    }
  }

  $effect(() => {
    const active = target;
    untrack(() => {
      if (!active) {
        scope.next();
        panel = null;
        error = '';
        busyDeviceId = null;
        return;
      }
      panel = null;
      error = '';
      busyDeviceId = null;
      void load(active, scope.next());
    });
  });

  $effect(() => untrack(() => () => scope.dispose()));
</script>

<Dialog.Root
  open={target !== null}
  onOpenChange={(next) => {
    if (!next) onClose();
  }}
>
  <Dialog.Content class="gap-5 p-6 sm:max-w-[400px]" data-testid="pair-phone-dialog">
    <Dialog.Header>
      <Dialog.Title>Pair your phone</Dialog.Title>
      <Dialog.Description>
        In Assembly on your phone, choose Pair a machine and point the camera at this code.
      </Dialog.Description>
    </Dialog.Header>

    {#if targets.length > 1 && onSelectTarget}
      <div class="flex flex-wrap items-center gap-1.5">
        {#each targets as option (option.machine ?? 'local')}
          {@const selected = (option.machine ?? '') === (target?.machine ?? '')}
          <Button
            variant={selected ? 'secondary' : 'ghost'}
            size="xs"
            onclick={() => onSelectTarget(option)}
          >
            {option.name}
          </Button>
        {/each}
      </div>
    {/if}

    {#if panel}
      <div class="flex flex-col items-center gap-3">
        <img
          src={panel.qr}
          alt="Pairing QR code for {target?.name ?? ''}"
          class="size-[220px] rounded-lg bg-white shadow-sm"
        />
        <p
          class="text-foreground font-mono text-[26px] font-semibold tracking-[0.12em]"
          aria-label="Pairing code {panel.pairing.code}"
          data-testid="pair-phone-code"
        >
          <span>{panel.pairing.code.slice(0, 4)}</span><span class="ml-3"
            >{panel.pairing.code.slice(4, 8)}</span
          ><span class="ml-3">{panel.pairing.code.slice(8)}</span>
        </p>
        <p
          class="text-muted-foreground max-w-full truncate font-mono text-[13px]"
          title={panel.pairing.url}
        >
          {panel.pairing.url}
        </p>
        <div class="text-muted-foreground flex items-center gap-2 text-[13px]">
          <span>Single use · expires at {time(panel.pairing.expiresAt)}</span>
          <Button variant="ghost" size="xs" onclick={newCode}>New code</Button>
        </div>
      </div>
    {:else if error}
      <div class="bg-secondary flex flex-col items-start gap-3 rounded-lg p-4">
        <p class="text-foreground text-[13px]">{error}</p>
        <Button variant="ghost" size="xs" onclick={newCode}>Try again</Button>
      </div>
    {:else}
      <div
        class="text-muted-foreground flex h-[220px] items-center justify-center gap-2 text-[13px]"
        role="status"
      >
        <WorkingSpinner size={12} />Making a pairing code…
      </div>
    {/if}

    {#if panel}
      <section class="flex flex-col gap-2 border-t pt-4">
        <div class="flex items-center justify-between">
          <h3 class="text-muted-foreground text-xs font-medium tracking-wide uppercase">
            Paired phones
          </h3>
          <Button
            variant="ghost"
            size="xs"
            onclick={() => {
              error = '';
              void reloadDevices(scope.next());
            }}
          >
            Refresh
          </Button>
        </div>
        {#each panel.devices as device (device.id)}
          <div class="flex items-center gap-3" data-testid={`paired-phone-${device.id}`}>
            <span
              class="bg-secondary text-muted-foreground flex size-8 shrink-0 items-center justify-center rounded-md"
            >
              <SmartphoneIcon class="size-4" />
            </span>
            <span class="flex min-w-0 flex-1 flex-col">
              <span class="text-foreground truncate text-[13px]">{device.name}</span>
              <span class="text-muted-foreground truncate text-sm">
                {device.lastSeenAt
                  ? `Last seen ${day(device.lastSeenAt)}, ${time(device.lastSeenAt)}`
                  : `Paired ${day(device.createdAt)} · not connected yet`}
              </span>
            </span>
            <Button
              variant="ghost"
              size="xs"
              disabled={busyDeviceId === device.id}
              onclick={() => void remove(device.id)}
            >
              {busyDeviceId === device.id ? 'Removing…' : 'Remove'}
            </Button>
          </div>
        {:else}
          <p class="text-muted-foreground text-[13px]">No phones paired yet.</p>
        {/each}
        {#if error}<p class="text-destructive text-[13px]" role="alert">{error}</p>{/if}
      </section>
    {/if}
  </Dialog.Content>
</Dialog.Root>

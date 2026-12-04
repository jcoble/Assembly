<!--
  ProviderProxySection.svelte — Opt-in US proxy controls inside a provider card's expanded drawer
  for remote machines. Persists mode in Desktop preferences (`off | auto | tailscale | ssh`) and
  displays live active transport (Tailscale vs SSH reverse tunnel) without mutating OS networking.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Globe from '@lucide/svelte/icons/globe';
  import {
    isSocketAbort,
    readProviderProxyStatus,
    saveProviderProxyMode,
    type ProviderProxyMode,
    type ProviderProxyStatusDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    machine: string;
    machineLabel: string;
    provider: string;
    providerName: string;
  }

  let { machine, machineLabel, provider, providerName }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  const MODES: { id: ProviderProxyMode; label: string }[] = [
    { id: 'off', label: 'Off' },
    { id: 'auto', label: 'Auto' },
    { id: 'tailscale', label: 'Tailscale' },
    { id: 'ssh', label: 'SSH tunnel' }
  ];

  let status = $state<ProviderProxyStatusDto | null>(null);
  let loading = $state(false);
  let savingMode = $state<ProviderProxyMode | null>(null);
  let errorText = $state('');

  const statusTone = $derived<'good' | 'attention' | 'bad' | 'neutral'>(
    status?.active
      ? 'good'
      : status?.lastErrorCode
        ? 'bad'
        : status && status.mode !== 'off'
          ? 'attention'
          : 'neutral'
  );

  const statusLabel = $derived.by(() => {
    if (!status || status.mode === 'off') return 'Off';
    if (status.active && status.activeTransport === 'tailscale') return 'Active · Tailscale';
    if (status.active && status.activeTransport === 'ssh') return 'Active · SSH tunnel';
    if (status.lastErrorCode) return 'Unavailable';
    return 'Standby';
  });

  async function refresh(targetMachine: string, targetProvider: string): Promise<void> {
    const signal = scope.next();
    loading = true;
    errorText = '';
    try {
      const next = await readProviderProxyStatus(
        { machine: targetMachine, provider: targetProvider },
        { signal, key: `proxy-status:${targetMachine}:${targetProvider}` }
      );
      if (signal.aborted) return;
      status = next;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorText = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  $effect(() => {
    const targetMachine = machine;
    const targetProvider = provider;
    untrack(() => {
      void refresh(targetMachine, targetProvider);
    });
  });

  async function selectMode(mode: ProviderProxyMode): Promise<void> {
    if (savingMode !== null) return;
    const signal = scope.next();
    savingMode = mode;
    errorText = '';
    try {
      const updated = await saveProviderProxyMode({ machine, provider, mode }, { signal });
      if (signal.aborted) return;
      status = updated;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorText = presentError(error).summary;
        void refresh(machine, provider);
      }
    } finally {
      if (!signal.aborted) savingMode = null;
    }
  }
</script>

<div class="border-border/60 flex flex-col gap-2 border-t pt-3">
  <div class="flex flex-wrap items-center justify-between gap-2">
    <span class="flex items-center gap-1.5 text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
      <Globe class="size-3" aria-hidden="true" />
      US Proxy ({machineLabel})
    </span>
    {#if loading && !status}
      <span class="flex items-center gap-1 text-[11px] text-[var(--color-text-3)]">
        <WorkingSpinner size={10} />Checking…
      </span>
    {:else}
      <Chip tone={statusTone} class="text-[11px]">{statusLabel}</Chip>
    {/if}
  </div>

  <p class="text-[12px] text-[var(--color-text-3)]">
    Route only {providerName} requests on {machineLabel} through this computer using an authenticated HTTPS proxy.
  </p>

  <div class="flex flex-wrap items-center gap-1.5">
    {#each MODES as option (option.id)}
      {@const currentMode = status?.mode ?? 'off'}
      <Button
        variant={currentMode === option.id ? 'secondary' : 'ghost'}
        size="xs"
        disabled={savingMode !== null}
        onclick={() => void selectMode(option.id)}
      >
        {#if savingMode === option.id}
          <WorkingSpinner size={10} />
        {/if}
        {option.label}
      </Button>
    {/each}
  </div>

  {#if status}
    <p class="text-[11.5px] text-[var(--color-text-3)]">
      {#if status.tailscaleRunning}
        Tailscale detected ({status.tailscaleIp ?? '100.x'}). Auto prefers Tailscale and falls back to SSH tunnel.
      {:else}
        Tailscale not running on this computer; Auto uses a dedicated SSH reverse tunnel.
      {/if}
    </p>
  {/if}

  {#if errorText || status?.lastError}
    <p class="text-destructive text-[11.5px]">{errorText || status?.lastError}</p>
  {/if}
</div>

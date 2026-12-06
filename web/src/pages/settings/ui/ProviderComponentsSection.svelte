<!--
  ProviderComponentsSection.svelte — Power Drawer "Components & Updates (<Machine>)" rows.
  Cleanly shows either 2-component (ACP adapter + CLI) or unified single-binary (CLI & Built-in
  ACP Runtime) rows with Check, Update, Install/Reinstall, and Homebrew external-manager notes.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import { providerOpsStore } from '@/entities/provider';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '../model/unifiedProviders';

  interface Props {
    entry: UnifiedProviderEntry;
    host: UnifiedProviderHost;
  }

  let { entry, host }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let busyKey = $state<string | null>(null);
  let statusNote = $state('');
  let errorNote = $state('');

  const isHomebrewManaged = $derived(
    (host.manager ?? '').toLowerCase() === 'homebrew' || (host.manager ?? '').toLowerCase() === 'system'
  );
  const displayManager = $derived.by(() => {
    const mgr = (host.manager ?? '').trim();
    if (!mgr || mgr.toLowerCase() === 'unknown') return null;
    return mgr;
  });
  const adapterMissing = $derived(
    host.state === 'adapter_missing' || host.detection?.adapterStatus === 'missing'
  );
  const cliMissing = $derived(
    host.state === 'cli_missing' || host.detection?.cliStatus === 'missing'
  );
  const adapterHasUpdate = $derived(
    Boolean(host.latestAdapterVersion && host.adapterVersion && host.latestAdapterVersion !== host.adapterVersion)
  );
  const cliHasUpdate = $derived(
    Boolean(host.latestCliVersion && host.cliVersion && host.latestCliVersion !== host.cliVersion)
  );

  async function handleCheck(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = 'check';
    statusNote = '';
    errorNote = '';
    try {
      await providerOpsStore.detectNow(host.isLocal ? '' : host.machineName, entry.id, { signal });
      if (!signal.aborted) statusNote = 'Versions refreshed.';
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorNote = presentError(error).summary;
      }
    } finally {
      if (busyKey === 'check') busyKey = null;
    }
  }

  async function handleComponentInstall(component: 'cli' | 'adapter' | 'all', forceRepair: boolean): Promise<void> {
    if (busyKey !== null) return;
    const key = `install:${component}`;
    const signal = scope.next();
    busyKey = key;
    statusNote = '';
    errorNote = '';
    try {
      await providerOpsStore.install(
        { machine: host.machineName, provider: entry.id, component, forceRepair },
        { signal }
      );
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorNote = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleComponentUpdate(component: 'cli' | 'adapter' | 'all'): Promise<void> {
    if (busyKey !== null) return;
    const key = `update:${component}`;
    const signal = scope.next();
    busyKey = key;
    statusNote = '';
    errorNote = '';
    try {
      const reply = await providerOpsStore.updateComponent(
        { machine: host.machineName, provider: entry.id, component },
        { signal }
      );
      if (!signal.aborted && reply.deferred) {
        statusNote = reply.deferReason || 'Deferred until active sessions on this machine finish.';
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorNote = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }
</script>

<div class="border-border/60 flex flex-col gap-2 border-t pt-3" data-testid="provider-components-section">
  <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
    Components &amp; Updates ({host.label})
  </span>

  <div class="border-border/60 divide-border/50 flex flex-col divide-y rounded-lg border bg-white/[0.015]">
    {#if entry.hasExternalAdapter}
      <!-- ACP adapter row -->
      <div class="flex flex-wrap items-center justify-between gap-2 px-3 py-2">
        <div class="flex min-w-0 flex-col gap-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-[12.5px] font-semibold">ACP adapter</span>
            <Chip tone={adapterMissing ? 'bad' : 'neutral'} class="text-[11px]">
              {adapterMissing
                ? 'Missing'
                : host.adapterLabel || (host.adapterVersion ? `${entry.id}-acp ${host.adapterVersion}` : 'Installed')}
            </Chip>
            {#if adapterHasUpdate}
              <Chip tone="good" class="text-[11px]">Update {host.latestAdapterVersion}</Chip>
            {/if}
          </div>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Bundled via Assembly-managed Node LTS · Side-by-side reload
          </span>
        </div>

        <div class="flex items-center gap-1.5">
          <Button variant="ghost" size="xs" disabled={busyKey !== null} onclick={() => void handleCheck()}>
            Check
          </Button>
          {#if adapterHasUpdate}
            <Button
              variant="default"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => void handleComponentUpdate('adapter')}
            >
              Update
            </Button>
          {/if}
          <Button
            variant="secondary"
            size="xs"
            disabled={busyKey !== null}
            onclick={() => void handleComponentInstall('adapter', true)}
          >
            {adapterMissing ? 'Repair' : 'Reinstall'}
          </Button>
        </div>
      </div>

      <!-- CLI row -->
      <div class="flex flex-wrap items-center justify-between gap-2 px-3 py-2">
        <div class="flex min-w-0 flex-col gap-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-[12.5px] font-semibold">CLI · {host.label}</span>
            <Chip tone={cliMissing ? 'bad' : 'neutral'} class="text-[11px]">
              {cliMissing ? 'Removed' : host.cliVersion || 'Installed'}
            </Chip>
            {#if displayManager}
              <Chip tone="neutral" class="text-[11px]">{displayManager}</Chip>
            {/if}
            {#if cliHasUpdate && !isHomebrewManaged}
              <Chip tone="good" class="text-[11px]">Update {host.latestCliVersion}</Chip>
            {/if}
          </div>
          <span class="font-mono text-[11.5px] text-[var(--color-text-3)]">
            {#if isHomebrewManaged}
              Managed via Homebrew — run brew upgrade {entry.cliBinaryName ?? entry.id}
            {:else}
              {host.cliPath || 'Auto-detected on PATH'}
            {/if}
          </span>
        </div>

        <div class="flex items-center gap-1.5">
          <Button variant="ghost" size="xs" disabled={busyKey !== null} onclick={() => void handleCheck()}>
            Check
          </Button>
          {#if cliHasUpdate && !isHomebrewManaged}
            <Button
              variant="default"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => void handleComponentUpdate('cli')}
            >
              Update
            </Button>
          {/if}
          {#if !isHomebrewManaged || cliMissing}
            <Button
              variant="secondary"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => void handleComponentInstall('cli', true)}
            >
              {cliMissing ? 'Install' : 'Reinstall'}
            </Button>
          {/if}
        </div>
      </div>
    {:else}
      <!-- Unified CLI & Built-in ACP Runtime row -->
      <div class="flex flex-wrap items-center justify-between gap-2 px-3 py-2">
        <div class="flex min-w-0 flex-col gap-0.5">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-[12.5px] font-semibold">CLI &amp; Built-in ACP Runtime</span>
            <Chip tone={cliMissing ? 'bad' : 'good'} class="text-[11px]">
              {cliMissing ? 'Removed' : host.cliVersion || host.adapterVersion || 'Installed'}
            </Chip>
            {#if displayManager}
              <Chip tone="neutral" class="text-[11px]">{displayManager}</Chip>
            {/if}
            {#if cliHasUpdate && !isHomebrewManaged}
              <Chip tone="good" class="text-[11px]">Update {host.latestCliVersion}</Chip>
            {/if}
          </div>
          <span class="font-mono text-[11.5px] text-[var(--color-text-3)]">
            {#if isHomebrewManaged}
              Managed via Homebrew — run brew upgrade {entry.cliBinaryName ?? entry.id}
            {:else}
              {host.cliPath || 'Built-in ACP runtime'}
            {/if}
          </span>
        </div>

        <div class="flex items-center gap-1.5">
          <Button variant="ghost" size="xs" disabled={busyKey !== null} onclick={() => void handleCheck()}>
            Check
          </Button>
          {#if cliHasUpdate && !isHomebrewManaged}
            <Button
              variant="default"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => void handleComponentUpdate('all')}
            >
              Update
            </Button>
          {/if}
          {#if !isHomebrewManaged || cliMissing}
            <Button
              variant="secondary"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => void handleComponentInstall('all', true)}
            >
              {cliMissing ? 'Install' : 'Reinstall'}
            </Button>
          {/if}
        </div>
      </div>
    {/if}
  </div>

  {#if statusNote}
    <p class="text-[11.5px] text-[var(--color-text-2)]">{statusNote}</p>
  {/if}
  {#if errorNote}
    <p class="text-[11.5px] text-rose-400">{errorNote}</p>
  {/if}
</div>

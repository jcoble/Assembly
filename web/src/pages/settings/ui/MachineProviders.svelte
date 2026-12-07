<!--
  MachineProviders.svelte — T3-inspired split-pane Providers view for one machine:
  left sidebar of auto-detected ACP providers + right detail pane with live Status & Sign-in,
  discovered Models, and Runtime configuration (`providers/runtimeRead` + `runtimeSave`).
  Zero hardcoded provider-name branches.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import type { MachineSummary } from '@/entities/machine';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { ProviderSignInPanel } from '@/features/provider-auth';
  import { fetchInstalledTools, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { notifyProviderSignedIn } from '@/shared/native-host';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { buildMachineProviderRows, type ProviderRow } from '../model/providerRows';
  import ProviderRuntimeSection from './ProviderRuntimeSection.svelte';

  let { machine }: { machine?: MachineSummary } = $props();

  const scope = createAbortScope();
  const checkAllScope = createAbortScope();
  let installedAdapters = $state<Record<string, string>>({});
  let loadError = $state('');
  let selectedProviderId = $state<string | null>(null);
  let checkingAll = $state(false);

  const isLocal = $derived(!machine || Boolean(machine.local) || machine.kind === 'local');
  const machineLabel = $derived(
    isLocal ? providerOpsStore.localMachineLabel : (machine?.name ?? 'Remote machine')
  );
  const engineMachine = $derived(
    isLocal
      ? socketConnectionStore.localEngineMachine
      : machine?.connected && machine.engine
        ? machine.engine
        : null
  );
  const catalogKey = $derived(isLocal ? 'local' : (machine?.name ?? 'local'));

  const adapterVersions = $derived.by(() => {
    const merged: Record<string, string> = { ...installedAdapters };
    for (const item of machine?.updates ?? []) {
      if (item.kind === 'adapter' && item.current) {
        merged[item.name] = item.current;
      }
    }
    return merged;
  });

  const rows = $derived.by(() => {
    const records = engineMachine ? providerDirectoryStore.forMachine(engineMachine) : [];
    const agents = providerDirectoryStore.agentsByMachine[catalogKey] ?? [];
    return buildMachineProviderRows(records, agents, adapterVersions);
  });

  const selectedRow = $derived<ProviderRow | null>(
    rows.find((row) => row.id === selectedProviderId) ?? rows[0] ?? null
  );

  $effect(() => {
    const targetEngine = engineMachine;
    const machineArg = isLocal ? '' : (machine?.name ?? '');
    const localMachine = isLocal;
    return untrack(() => {
      const signal = scope.next();
      const stopWatch = targetEngine ? providerDirectoryStore.watchMachine(targetEngine) : null;
      void loadMachineProviders(machineArg, localMachine, signal);
      return () => {
        stopWatch?.();
      };
    });
  });

  $effect(() => {
    if (rows.length > 0 && (!selectedProviderId || !rows.some((r) => r.id === selectedProviderId))) {
      selectedProviderId = rows[0].id;
    }
  });

  $effect(() =>
    untrack(() => () => {
      scope.dispose();
      checkAllScope.dispose();
    })
  );

  async function loadMachineProviders(
    machineArg: string,
    localMachine: boolean,
    signal: AbortSignal
  ): Promise<void> {
    loadError = '';
    try {
      await providerDirectoryStore.refreshAgents(machineArg);
      if (signal.aborted) return;
      if (localMachine) {
        const tools = await fetchInstalledTools({ signal });
        if (!signal.aborted) {
          installedAdapters = tools.adapters ?? {};
        }
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        loadError = error instanceof Error ? error.message : String(error);
      }
    }
  }

  async function handleCheckAll(): Promise<void> {
    if (!engineMachine || checkingAll) return;
    const signal = checkAllScope.next();
    checkingAll = true;
    loadError = '';
    try {
      for (const row of rows) {
        if (signal.aborted) return;
        if (!row.entityId || row.checking) continue;
        await providerDirectoryStore.checkProvider({
          entityId: row.entityId,
          machine: engineMachine,
          expectedVersion: row.version,
          signal
        });
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        loadError = error instanceof Error ? error.message : String(error);
      }
    } finally {
      if (!signal.aborted) checkingAll = false;
    }
  }

  function dotColorClass(tone: ProviderRow['tone']): string {
    switch (tone) {
      case 'good':
        return 'bg-emerald-400';
      case 'attention':
        return 'bg-amber-400';
      case 'bad':
        return 'bg-rose-400';
      default:
        return 'bg-[var(--color-text-3)]/50';
    }
  }
</script>

<div class="flex flex-col gap-2.5" data-testid="machine-providers">
  <div class="flex items-center justify-between gap-2 px-1">
    <div class="flex items-center gap-2">
      <span class="text-[13px] font-medium">{machineLabel}</span>
      <span class="text-[12px] text-[var(--color-text-3)]">
        {rows.length} {rows.length === 1 ? 'provider' : 'providers'} detected
      </span>
    </div>
    {#if rows.length > 0 && engineMachine}
      <Button
        variant="ghost"
        size="sm"
        disabled={checkingAll}
        onclick={() => void handleCheckAll()}
      >
        {#if checkingAll}
          <WorkingSpinner size={12} />Checking all…
        {:else}
          <RefreshCw class="size-3.5" aria-hidden="true" />Check all
        {/if}
      </Button>
    {/if}
  </div>

  {#if loadError}
    <p class="px-1 text-[12.5px] text-[var(--color-text-2)]">
      Couldn't read providers: {loadError}
    </p>
  {:else if providerDirectoryStore.error && rows.length === 0}
    <p class="px-1 text-[12.5px] text-[var(--color-text-2)]">
      Couldn't read providers: {providerDirectoryStore.error}
    </p>
  {/if}

  {#if rows.length === 0 && !loadError}
    <p class="px-2 py-4 text-[13px] text-[var(--color-text-3)]">
      No ACP providers detected on {machineLabel}. Install a supported provider CLI or run Updates.
    </p>
  {:else if selectedRow}
    <div
      class="border-border/70 bg-background/40 grid grid-cols-1 overflow-hidden rounded-xl border md:grid-cols-[232px_1fr]"
    >
      <!-- Left T3-style provider list -->
      <div
        class="border-border/70 divide-border/50 flex flex-col divide-y border-b md:border-r md:border-b-0"
        role="listbox"
        aria-label={`Providers on ${machineLabel}`}
      >
        {#each rows as row (row.id)}
          {@const active = row.id === selectedRow.id}
          <button
            type="button"
            role="option"
            aria-selected={active}
            data-testid="provider-row"
            class="flex w-full items-start gap-2.5 px-3 py-2.5 text-left transition-colors {active
              ? 'bg-secondary/75 text-foreground'
              : 'hover:bg-accent/40 text-foreground/90'}"
            onclick={() => (selectedProviderId = row.id)}
          >
            <ProviderIcon icon={row.icon} remote={!isLocal} size={15} />
            <div class="flex min-w-0 flex-1 flex-col gap-0.5">
              <div class="flex items-baseline gap-1.5">
                <span class="truncate text-[13px] font-semibold">{row.name}</span>
                {#if row.adapterVersion}
                  <span class="shrink-0 font-mono text-[11px] text-[var(--color-text-3)]">
                    v{row.adapterVersion}
                  </span>
                {/if}
              </div>
              <span class="truncate text-[11.5px] text-[var(--color-text-3)]">
                {row.subtitle}
              </span>
            </div>
            <span
              class="mt-1.5 size-2 shrink-0 rounded-full {dotColorClass(row.tone)}"
              title={row.state}
              aria-label={row.state}
            ></span>
          </button>
        {/each}
      </div>

      <!-- Right T3-style provider detail pane -->
      <div class="flex min-w-0 flex-col gap-5 p-4">
        <div class="border-border/60 flex items-center justify-between gap-3 border-b pb-3">
          <div class="flex min-w-0 items-center gap-2.5">
            <ProviderIcon icon={selectedRow.icon} remote={!isLocal} size={18} />
            <div class="flex min-w-0 flex-col">
              <span class="truncate text-[15px] font-semibold">{selectedRow.name}</span>
              <span class="truncate font-mono text-[11.5px] text-[var(--color-text-3)]">
                {selectedRow.adapter}
              </span>
            </div>
          </div>
          {#if selectedRow.adapterVersion}
            <Chip tone="neutral" class="font-mono text-[11px]">v{selectedRow.adapterVersion}</Chip>
          {/if}
        </div>

        {#if engineMachine && selectedRow.entityId}
          <section class="flex flex-col gap-2">
            <h4 class="text-[12px] font-semibold tracking-wide text-[var(--color-text-2)] uppercase">
              Status &amp; Sign-in
            </h4>
            <ProviderSignInPanel
              target={{
                machine: engineMachine,
                machineLabel,
                provider: selectedRow.id,
                providerName: selectedRow.name,
                providerTargetId: selectedRow.entityId,
                accountContext: selectedRow.accountContext,
                icon: selectedRow.icon
              }}
              onSignedIn={() => notifyProviderSignedIn()}
            />
          </section>
        {/if}

        <section class="flex flex-col gap-2">
          <h4 class="text-[12px] font-semibold tracking-wide text-[var(--color-text-2)] uppercase">
            Models
          </h4>
          {#if selectedRow.models.length > 0}
            <div class="flex flex-wrap gap-1.5">
              {#each selectedRow.models as model (model)}
                <Chip tone="neutral" class="text-[11.5px]">{model}</Chip>
              {/each}
            </div>
          {:else}
            <p class="text-[12px] text-[var(--color-text-3)]">
              Run <strong>Check</strong> to load the models advertised by {selectedRow.name}.
            </p>
          {/if}
        </section>

        {#if engineMachine}
          <ProviderRuntimeSection
            machine={engineMachine}
            detectMachine={isLocal ? '' : (machine?.name ?? '')}
            provider={selectedRow.id}
            providerName={selectedRow.name}
          />
        {/if}
      </div>
    </div>
  {/if}
</div>

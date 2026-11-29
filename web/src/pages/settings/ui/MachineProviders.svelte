<!-- One machine's providers: dynamic ACP rows from `providerDirectoryStore` (`providers` Engine
     stream + `machines/agents`) and `.NET` `updates/installed` / `machines` topic. Zero hardcoded
     provider-name branches. -->
<script lang="ts">
  import { untrack } from 'svelte';
  import type { MachineSummary } from '@/entities/machine';
  import { providerDirectoryStore } from '@/entities/provider';
  import { fetchInstalledTools, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { buildMachineProviderRows, type ProviderRow } from '../model/providerRows';

  let { machine }: { machine?: MachineSummary } = $props();

  const scope = createAbortScope();
  let installedAdapters = $state<Record<string, string>>({});
  let loadError = $state('');
  let checkingId = $state<string | null>(null);

  const isLocal = $derived(!machine || Boolean(machine.local) || machine.kind === 'local');
  const engineMachine = $derived(
    isLocal
      ? socketConnectionStore.localEngineMachine
      : (machine?.engine ?? machine?.name ?? null)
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

  $effect(() => untrack(() => () => scope.dispose()));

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

  async function triggerCheck(row: ProviderRow): Promise<void> {
    if (!row.entityId || !engineMachine || checkingId === row.id) return;
    checkingId = row.id;
    loadError = '';
    try {
      await providerDirectoryStore.checkProvider({
        entityId: row.entityId,
        machine: engineMachine,
        expectedVersion: row.version
      });
    } catch (error) {
      if (!isSocketAbort(error)) {
        loadError = error instanceof Error ? error.message : String(error);
      }
    } finally {
      if (checkingId === row.id) checkingId = null;
    }
  }
</script>

<div class="flex flex-col gap-2" data-testid="machine-providers">
  <p class="text-muted-foreground px-1 text-[13px] font-medium">
    {isLocal ? 'This machine' : (machine?.name ?? 'Remote machine')}
  </p>
  {#if loadError}
    <p class="text-muted-foreground px-1 text-[13px]">Couldn't read the providers: {loadError}</p>
  {:else if providerDirectoryStore.error && rows.length === 0}
    <p class="text-muted-foreground px-1 text-[13px]">
      Couldn't read the providers: {providerDirectoryStore.error}
    </p>
  {/if}
  {#if rows.length === 0 && !loadError}
    <p class="text-muted-foreground px-1 text-[13px]">No ACP providers configured on this machine.</p>
  {/if}
  {#each rows as row (row.id)}
    <div
      class="bg-secondary/40 flex flex-col gap-1.5 rounded-lg px-3 py-2.5 shadow-sm"
      data-testid="provider-row"
    >
      <div class="flex items-center gap-2">
        <span class="text-[14px] font-semibold">{row.name}</span>
        <span class="text-muted-foreground font-mono text-[12px]">{row.adapter}</span>
        <div class="ml-auto flex items-center gap-2">
          {#if row.canCheck}
            <Button
              variant="ghost"
              size="sm"
              disabled={checkingId === row.id}
              onclick={() => void triggerCheck(row)}
            >
              {checkingId === row.id ? 'Checking…' : 'Check'}
            </Button>
          {/if}
          <Chip tone={row.tone} class="text-[12px]">{row.state}</Chip>
        </div>
      </div>
      {#if row.models.length}
        <p class="text-[13px]">
          <span class="text-muted-foreground">Models:</span> {row.models.join(' · ')}
        </p>
      {/if}
      {#if row.detail}
        <p class="text-muted-foreground text-[13px] break-words">{row.detail}</p>
      {/if}
      <p class="text-muted-foreground text-[13px]">{row.flags.join(' · ')}</p>
    </div>
  {/each}
</div>

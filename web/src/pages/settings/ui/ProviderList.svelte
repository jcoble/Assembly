<!--
  ProviderList.svelte — Unified "Subscription Deck" for Settings → Providers.
  One switch per subscription across This Mac + all remotes, zero manual Check gate,
  zero-CPU lazy probing, and 1-click Power Drawer for models, per-machine status & paths.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { providerDirectoryStore } from '@/entities/provider';
  import { fetchInstalledTools, isSocketAbort, socketConnectionStore } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { buildUnifiedProviders } from '../model/unifiedProviders';
  import UnifiedProviderCard from './UnifiedProviderCard.svelte';

  const loadScope = createAbortScope();
  let localInstalledAdapters = $state<Record<string, string>>({});

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );

  const watchKey = $derived(
    [
      socketConnectionStore.localEngineMachine ?? '',
      ...remoteMachines.map(
        (m) =>
          `${m.name}:${isMachineConnected(m) ? '1' : '0'}:${machineDirectoryStore.engineIdFor(m.name) ?? ''}`
      )
    ].join('|')
  );

  const providers = $derived(
    buildUnifiedProviders({
      localEngineMachine: socketConnectionStore.localEngineMachine,
      machines: machineDirectoryStore.list,
      remoteEngineIds: machineDirectoryStore.engineByName,
      records: providerDirectoryStore.list,
      agentsByMachine: providerDirectoryStore.agentsByMachine,
      localInstalledAdapters,
      disabledIds: providerDirectoryStore.disabledIds
    })
  );

  // Watch local + connected mirrored remote Engine streams & refresh agent catalogs.
  $effect(() => {
    void watchKey;
    const localEngine = socketConnectionStore.localEngineMachine;
    const connectedRemotes = remoteMachines.filter(isMachineConnected);
    const engineIds = connectedRemotes
      .map((remote) => machineDirectoryStore.engineIdFor(remote.name))
      .filter((id): id is string => Boolean(id));
    return untrack(() => {
      const stops: (() => void)[] = [];
      if (localEngine) {
        stops.push(providerDirectoryStore.watchMachine(localEngine));
      }
      for (const engineId of engineIds) {
        stops.push(providerDirectoryStore.watchMachine(engineId));
      }
      void refreshAll(connectedRemotes.map((m) => m.name));
      return () => {
        for (const stop of stops) stop();
      };
    });
  });

  // Zero-CPU lazy auto-check: probes each enabled provider at most once when no cached check exists.
  $effect(() => {
    for (const entry of providers) {
      if (!entry.enabled) continue;
      for (const host of entry.hosts) {
        if (!host.engineMachine || !host.entityId) continue;
        if (host.record && (host.record.checkedMs !== null || host.record.authState === 'checking')) {
          continue;
        }
        const machine = host.engineMachine;
        const entityId = host.entityId;
        const record = host.record;
        untrack(() => {
          void providerDirectoryStore.ensureChecked({ entityId, machine, record });
        });
      }
    }
  });

  $effect(() => untrack(() => () => loadScope.dispose()));

  async function refreshAll(connectedRemoteNames: string[]): Promise<void> {
    const signal = loadScope.next();
    try {
      await providerDirectoryStore.refreshAgents('');
      if (signal.aborted) return;
      const tools = await fetchInstalledTools({ signal });
      if (!signal.aborted) {
        localInstalledAdapters = tools.adapters ?? {};
      }
      for (const name of connectedRemoteNames) {
        if (signal.aborted) return;
        await providerDirectoryStore.refreshAgents(name);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        // Store keeps prior catalog; inline machine state handles offline recovery.
      }
    }
  }
</script>

<div class="flex flex-col gap-3 p-4" data-testid="provider-list">
  <div class="flex flex-col gap-0.5 px-0.5">
    <p class="text-[12.5px] leading-[1.45] text-[var(--color-text-2)]">
      Use the AI subscriptions you already pay for—or connect OpenAI-compatible API keys
      (OpenRouter, OpenScale, etc.; Anthropic and Google stay subscription sign-in only). Turn a
      provider on once and Assembly keeps it ready across This Mac and your connected machines.
    </p>
  </div>

  {#if providers.length === 0}
    <p class="px-1 py-4 text-[13px] text-[var(--color-text-3)]">
      No AI providers found on this machine yet. Sign in to a supported provider or check Updates in General.
    </p>
  {:else}
    <div class="flex flex-col gap-2.5">
      {#each providers as entry (entry.id)}
        <UnifiedProviderCard {entry} />
      {/each}
    </div>
  {/if}
</div>

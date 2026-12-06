<!--
  ProviderList.svelte — Unified "Subscription Deck" for Settings → Providers.
  One switch per subscription across This Mac + all remotes, `+ Add provider` for generic
  Custom ACP (V1/V2 auto-detect) and OpenAI-compatible API keys, zero-CPU lazy probing, and
  1-click Power Drawer for models, per-machine status & paths.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Plus from '@lucide/svelte/icons/plus';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import {
    fetchInstalledTools,
    isSocketAbort,
    readProviderRuntime,
    removeCustomProvider,
    socketConnectionStore,
    subscribeProviderRuntime
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { notifyProvidersChanged } from '@/shared/native-host';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    buildUnifiedProviders,
    type UnifiedProviderEntry,
    type UnifiedProviderHost
  } from '../model/unifiedProviders';
  import AddProviderModal, {
    type EditProviderRequest,
    type TargetMachineOption
  } from './AddProviderModal.svelte';
  import DetectedProvidersBanner from './DetectedProvidersBanner.svelte';
  import ProviderUninstallModal, { type ProviderUninstallRequest } from './ProviderUninstallModal.svelte';
  import UnifiedProviderCard from './UnifiedProviderCard.svelte';

  const loadScope = createAbortScope();
  const toolsScope = createAbortScope();
  const removeScope = createAbortScope();
  let localInstalledAdapters = $state<Record<string, string>>({});
  let expandedProviderId = $state<string | null>(null);
  let modalOpen = $state(false);
  let editingProvider = $state<EditProviderRequest | null>(null);
  let pendingRemove = $state<{
    entry: UnifiedProviderEntry;
    host: UnifiedProviderHost;
  } | null>(null);
  let pendingUninstall = $state<ProviderUninstallRequest | null>(null);
  let removing = $state(false);
  let removeError = $state('');
  let loadError = $state('');

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );

  const targetMachines = $derived.by<TargetMachineOption[]>(() => {
    const out: TargetMachineOption[] = [];
    if (socketConnectionStore.localEngineMachine) {
      out.push({
        catalogKey: 'local',
        label: providerOpsStore.localMachineLabel,
        engineMachine: socketConnectionStore.localEngineMachine
      });
    }
    for (const remote of remoteMachines) {
      if (!isMachineConnected(remote)) continue;
      const engineId = machineDirectoryStore.engineIdFor(remote.name);
      if (engineId) {
        out.push({
          catalogKey: remote.name,
          label: remote.name,
          engineMachine: engineId
        });
      }
    }
    return out;
  });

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
      disabledIds: providerDirectoryStore.disabledIds,
      localMachineLabel: providerOpsStore.localMachineLabel,
      catalogRecipes: providerOpsStore.recipes,
      policiesByProvider: providerOpsStore.policiesByProvider,
      detectionsByKey: providerOpsStore.detectionsByKey,
      opsByKey: providerOpsStore.opsByKey,
      catalogLoaded: providerOpsStore.catalogLoaded
    })
  );

  // Watch local + connected mirrored remote Engine streams & provider_runtime updates.
  $effect(() => {
    void watchKey;
    const localEngine = socketConnectionStore.localEngineMachine;
    const connectedRemotes = remoteMachines.filter(isMachineConnected);
    const remoteEnginePairs = connectedRemotes
      .map((remote) => ({
        name: remote.name,
        engineId: machineDirectoryStore.engineIdFor(remote.name)
      }))
      .filter((pair): pair is { name: string; engineId: string } => Boolean(pair.engineId));
    return untrack(() => {
      const stops: (() => void)[] = [];
      if (localEngine) {
        stops.push(providerDirectoryStore.watchMachine(localEngine));
        stops.push(
          subscribeProviderRuntime(localEngine, (event) => {
            if (event.type === 'change') {
              void providerDirectoryStore.refreshAgents('');
              void refreshLocalInstalledAdapters();
            }
          })
        );
      }
      for (const pair of remoteEnginePairs) {
        stops.push(providerDirectoryStore.watchMachine(pair.engineId));
        stops.push(
          subscribeProviderRuntime(pair.engineId, (event) => {
            if (event.type === 'change') {
              void providerDirectoryStore.refreshAgents(pair.name);
            }
          })
        );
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
        if (!host.engineMachine || !host.entityId || !host.isInstalled) continue;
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

  // Auto-open seamless 1-click Sign-In when a newly provisioned provider completes and needs login.
  $effect(() => {
    const pendingId = providerOpsStore.pendingAutoSignInProvider;
    if (!pendingId) return;
    const entry = providers.find((p) => p.id === pendingId);
    if (!entry || entry.installing || !entry.provisioned) return;
    if (entry.brokenAction || entry.aggregateOp?.error) {
      untrack(() => providerOpsStore.clearPendingAutoSignIn(pendingId));
      return;
    }
    if (entry.hosts.some((h) => h.state === 'checking')) return;
    const signInHost = entry.needsSignInHost;
    if (signInHost?.engineMachine && signInHost.entityId) {
      untrack(() => {
        providerOpsStore.clearPendingAutoSignIn(pendingId);
        providerSignInModalStore.open({
          machine: signInHost.engineMachine!,
          machineLabel: signInHost.label,
          provider: entry.id,
          providerName: entry.name,
          providerTargetId: signInHost.entityId!,
          accountContext: signInHost.accountContext,
          icon: entry.icon
        });
      });
      return;
    }
    if (entry.hosts.some((h) => h.state === 'signed_in')) {
      untrack(() => providerOpsStore.clearPendingAutoSignIn(pendingId));
    }
  });

  const localAgentsKey = $derived(
    (providerDirectoryStore.agentsByMachine.local ?? [])
      .map((a) => `${a.id}:${a.providerTargetId ?? ''}`)
      .join('|')
  );
  let lastLocalAgentsKey = '';

  $effect(() => {
    const key = localAgentsKey;
    if (key === lastLocalAgentsKey) return;
    lastLocalAgentsKey = key;
    untrack(() => {
      void refreshLocalInstalledAdapters();
    });
  });

  $effect(() =>
    untrack(() => () => {
      loadScope.dispose();
      toolsScope.dispose();
      removeScope.dispose();
    })
  );

  async function refreshLocalInstalledAdapters(): Promise<void> {
    const signal = toolsScope.next();
    try {
      const tools = await fetchInstalledTools({ signal });
      if (!signal.aborted) {
        localInstalledAdapters = tools.adapters ?? {};
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        // Best-effort adapter inventory refresh; keep last known map on transient failures.
      }
    }
  }

  async function refreshAll(connectedRemoteNames: string[]): Promise<void> {
    const signal = loadScope.next();
    loadError = '';
    try {
      await Promise.all([
        providerDirectoryStore.refreshAgents(''),
        providerOpsStore.loadCatalog({ signal }),
        providerOpsStore.detectNow('', undefined, { signal })
      ]);
      if (signal.aborted) return;
      const tools = await fetchInstalledTools({ signal });
      if (!signal.aborted) {
        localInstalledAdapters = tools.adapters ?? {};
      }
      for (const name of connectedRemoteNames) {
        if (signal.aborted) return;
        await Promise.all([
          providerDirectoryStore.refreshAgents(name),
          providerOpsStore.detectNow(name, undefined, { signal })
        ]);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        loadError = presentError(error).summary;
      }
    }
  }

  function openAddModal(): void {
    editingProvider = null;
    modalOpen = true;
  }

  function openEditModal(
    entry: UnifiedProviderEntry,
    host: UnifiedProviderHost,
    focusKey: boolean
  ): void {
    if (!host.engineMachine) return;
    editingProvider = {
      machine: host.engineMachine,
      catalogKey: host.machineName,
      machineLabel: host.label,
      providerId: entry.id,
      origin: host.isApiKey || entry.isApiKey ? 'openai' : 'custom',
      focusKey
    };
    modalOpen = true;
  }

  function openRemoveConfirm(entry: UnifiedProviderEntry, host: UnifiedProviderHost): void {
    removeError = '';
    pendingRemove = { entry, host };
  }

  async function handleSavedProvider(
    catalogKey: string,
    engineMachine: string,
    providerId: string
  ): Promise<void> {
    const machineArg = catalogKey === 'local' ? '' : catalogKey;
    const agents = await providerDirectoryStore.refreshAgents(machineArg);
    notifyProvidersChanged();
    const match = agents.find((a) => a.id === providerId);
    const entityId = match?.providerTargetId ?? `${providerId}/`;
    const record =
      providerDirectoryStore.list.find(
        (r) => r.machine === engineMachine && r.id === providerId
      ) ?? null;
    try {
      await providerDirectoryStore.checkProvider({
        entityId,
        machine: engineMachine,
        expectedVersion: record?.version ?? 0
      });
    } catch (error) {
      if (!isSocketAbort(error)) {
        loadError = `Saved provider, but initial status check failed: ${presentError(error).summary}`;
      }
    }
  }

  async function confirmRemove(): Promise<void> {
    const target = pendingRemove;
    if (!target || !target.host.engineMachine || removing) return;
    const signal = removeScope.next();
    removing = true;
    removeError = '';
    try {
      const runtime = await readProviderRuntime(
        { machine: target.host.engineMachine, provider: target.entry.id },
        { signal }
      );
      if (signal.aborted) return;
      await removeCustomProvider(
        {
          machine: target.host.engineMachine,
          provider: target.entry.id,
          expectedRevision: runtime.revision
        },
        { signal }
      );
      if (signal.aborted) return;
      const machineArg = target.host.isLocal ? '' : target.host.machineName;
      await providerDirectoryStore.refreshAgents(machineArg);
      notifyProvidersChanged();
      pendingRemove = null;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        removeError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) removing = false;
    }
  }
</script>

<div class="flex flex-col gap-3 p-4" data-testid="provider-list">
  <div class="flex items-start justify-between gap-3 px-0.5">
    <p class="text-[12.5px] leading-[1.45] text-[var(--color-text-2)]">
      Use the AI subscriptions you already pay for—or connect OpenAI-compatible API keys
      (OpenRouter, OpenScale, Ollama, custom URL) and generic ACP CLIs. Turn a provider on once and
      Assembly keeps it ready across {providerOpsStore.localMachineLabel} and your connected machines.
    </p>
    <Button
      variant="secondary"
      size="sm"
      class="shrink-0"
      disabled={targetMachines.length === 0}
      onclick={openAddModal}
      data-testid="add-provider-btn"
    >
      <Plus class="size-3.5" aria-hidden="true" />
      Add provider
    </Button>
  </div>

  <DetectedProvidersBanner {providers} />

  {#if loadError || providerOpsStore.catalogError}
    <p class="text-destructive px-0.5 text-[12px]" role="alert">
      {loadError || providerOpsStore.catalogError}
    </p>
  {/if}

  {#if !providerOpsStore.catalogLoaded && providers.length === 0}
    <div class="flex items-center gap-2 px-1 py-4 text-[13px] text-[var(--color-text-3)]">
      <WorkingSpinner size={12} />
      <span>Scanning {providerOpsStore.localMachineLabel}…</span>
    </div>
  {:else if providers.length === 0}
    <p class="px-1 py-4 text-[13px] text-[var(--color-text-3)]">
      No AI providers configured yet. Click Add provider to connect one.
    </p>
  {:else}
    <div class="flex flex-col gap-2.5">
      {#each providers as entry (entry.id)}
        <UnifiedProviderCard
          {entry}
          expanded={expandedProviderId === entry.id}
          onToggleExpand={() =>
            (expandedProviderId = expandedProviderId === entry.id ? null : entry.id)}
          onEditCustom={openEditModal}
          onRemoveCustom={openRemoveConfirm}
          onUninstall={(req) => (pendingUninstall = req)}
        />
      {/each}
    </div>
  {/if}
</div>

<AddProviderModal
  open={modalOpen}
  machines={targetMachines}
  editing={editingProvider}
  onClose={() => {
    modalOpen = false;
    editingProvider = null;
  }}
  onSaved={(catalogKey, engineMachine, providerId) =>
    void handleSavedProvider(catalogKey, engineMachine, providerId)}
/>

<ProviderUninstallModal
  request={pendingUninstall}
  onClose={() => (pendingUninstall = null)}
/>

<AlertDialog.Root
  open={pendingRemove !== null}
  onOpenChange={(next) => {
    if (!next && !removing) {
      pendingRemove = null;
      removeError = '';
    }
  }}
>
  <AlertDialog.Content data-occludes-chat="">
    <AlertDialog.Header>
      <AlertDialog.Title>Remove {pendingRemove?.entry.name}?</AlertDialog.Title>
      <AlertDialog.Description>
        Removes this custom provider from {pendingRemove?.host.label}{#if pendingRemove?.entry.isApiKey}{' '}and
          deletes its stored API key and saved sessions{/if}. Existing chat transcripts remain in
        your history.
      </AlertDialog.Description>
    </AlertDialog.Header>
    {#if removeError}
      <p class="text-[12px] text-rose-400">{removeError}</p>
    {/if}
    <AlertDialog.Footer>
      <AlertDialog.Cancel disabled={removing}>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        disabled={removing}
        onclick={() => void confirmRemove()}
        data-testid="confirm-remove-provider-btn"
      >
        {#if removing}
          <WorkingSpinner size={12} />Removing…
        {:else}
          Remove
        {/if}
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

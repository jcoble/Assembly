<!--
  ProviderPowerDrawer.svelte — Expanded "Power Drawer" inside UnifiedProviderCard showing
  models, per-machine live progress & install/repair/sign-in/sign-out/overflow controls,
  runtime paths & two-track Components & Updates gated on installation, and Uninstall everywhere.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { connectMachine, isSocketAbort, signOutProvider } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { notifyProviderSignedIn, notifyProvidersChanged } from '@/shared/native-host';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { hostHasRuntimeAccess, signOutProviderHosts } from '../model/providerHostActions';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '../model/unifiedProviders';
  import ProviderComponentsSection from './ProviderComponentsSection.svelte';
  import ProviderDrawerHostRow from './ProviderDrawerHostRow.svelte';
  import ProviderProxySection from './ProviderProxySection.svelte';
  import ProviderRuntimeSection from './ProviderRuntimeSection.svelte';
  import type { ProviderUninstallRequest } from './ProviderUninstallModal.svelte';

  interface Props {
    entry: UnifiedProviderEntry;
    focusMachine?: string | null;
    onEditCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost, focusKey: boolean) => void;
    onRemoveCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost) => void;
    onUninstall?: (request: ProviderUninstallRequest) => void;
  }

  let { entry, focusMachine = null, onEditCustom, onRemoveCustom, onUninstall }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let runtimeMachineKey = $state<string | null>(null);
  let busyKey = $state<string | null>(null);
  let statusNote = $state('');
  let actionError = $state('');

  const runtimeCandidateHosts = $derived(
    entry.hosts.filter(
      (host) => Boolean(host.engineMachine) && (hostHasRuntimeAccess(host) || host.state === 'installing')
    )
  );

  const selectedRuntimeHost = $derived<UnifiedProviderHost | null>(
    runtimeCandidateHosts.find((host) => host.machineName === (runtimeMachineKey ?? focusMachine)) ??
      runtimeCandidateHosts.find((host) => hostHasRuntimeAccess(host)) ??
      runtimeCandidateHosts[0] ??
      null
  );

  function openSignIn(host: UnifiedProviderHost): void {
    if (!host.engineMachine || !host.entityId) return;
    providerSignInModalStore.open({
      machine: host.engineMachine,
      machineLabel: host.label,
      provider: entry.id,
      providerName: entry.name,
      providerTargetId: host.entityId,
      accountContext: host.accountContext,
      icon: entry.icon
    });
  }

  async function runHostAction(
    key: string,
    fn: (signal: AbortSignal) => Promise<void>
  ): Promise<{ ok: boolean; error?: string }> {
    if (busyKey !== null) {
      return { ok: false, error: 'Another action is currently running.' };
    }
    const signal = scope.next();
    busyKey = key;
    statusNote = '';
    actionError = '';
    try {
      await fn(signal);
      return { ok: true };
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        const msg = presentError(error).summary;
        actionError = msg;
        return { ok: false, error: msg };
      }
      return { ok: false };
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  function handleInstallHost(host: UnifiedProviderHost): void {
    void runHostAction(`install:${host.machineName}`, async (signal) => {
      if (!entry.provisioned) {
        await providerOpsStore.provision(
          { provider: entry.id, provisioned: true, machines: [host.machineName] },
          { signal, autoOpenSignIn: true }
        );
      } else {
        await providerOpsStore.install(
          { machine: host.machineName, provider: entry.id },
          { signal }
        );
      }
    });
  }

  function handleRepairHost(
    host: UnifiedProviderHost,
    component: 'cli' | 'adapter' | 'all',
    resetCustomPath = false
  ): Promise<{ ok: boolean; error?: string }> {
    return runHostAction(`repair:${host.machineName}`, async (signal) => {
      await providerOpsStore.install(
        {
          machine: host.machineName,
          provider: entry.id,
          component,
          forceRepair: !resetCustomPath,
          resetCustomPath
        },
        { signal }
      );
    });
  }

  function handleUpdateCliHost(host: UnifiedProviderHost): void {
    void runHostAction(`update:${host.machineName}`, async (signal) => {
      const reply = await providerOpsStore.updateComponent(
        { machine: host.machineName, provider: entry.id, component: 'cli' },
        { signal }
      );
      if (!signal.aborted && reply.deferred) {
        statusNote = reply.deferReason || 'Deferred until active sessions on this machine finish.';
      }
    });
  }

  function handleSignOutHost(host: UnifiedProviderHost): void {
    void runHostAction(`signout:${host.machineName}`, async (signal) => {
      await signOutProviderHosts(
        entry.id,
        [host],
        {
          signOutProvider,
          detectNow: (m, p, o) => providerOpsStore.detectNow(m, p, o),
          notifyProvidersChanged
        },
        signal
      );
    });
  }

  function handleRecheckHost(host: UnifiedProviderHost): void {
    void runHostAction(`recheck:${host.machineName}`, async (signal) => {
      await providerOpsStore.detectNow(host.isLocal ? '' : host.machineName, entry.id, { signal });
      if (signal.aborted) return;
      if (host.engineMachine && host.entityId) {
        await providerDirectoryStore.checkProvider({
          entityId: host.entityId,
          machine: host.engineMachine,
          expectedVersion: host.record?.version ?? 0,
          signal
        });
        if (!signal.aborted) notifyProviderSignedIn();
      }
    });
  }

  function handleRegionRecheckHost(host: UnifiedProviderHost): void {
    if (host.op && (host.op.state === 'failed' || host.op.state === 'blocked')) {
      handleInstallHost(host);
      return;
    }
    handleRecheckHost(host);
  }

  function handleConnectHost(host: UnifiedProviderHost): void {
    if (host.isLocal) return;
    void runHostAction(`connect:${host.machineName}`, async (signal) => {
      await connectMachine(host.machineName, { signal });
    });
  }

  function handleCancelHostOp(host: UnifiedProviderHost): void {
    const op = host.op;
    if (!op || !op.cancellable) return;
    void runHostAction(`cancel:${host.machineName}`, async (signal) => {
      await providerOpsStore.cancelOp({ opId: op.opId, machine: host.machineName }, { signal });
    });
  }
</script>

<div class="border-border/60 bg-background/40 flex flex-col gap-4 border-t px-4 py-3.5" data-testid={`provider-drawer-${entry.id}`}>
  {#if entry.models.length > 0}
    <div class="flex flex-col gap-1.5">
      <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
        Available models
      </span>
      <div class="flex flex-wrap gap-1.5">
        {#each entry.models as model (model)}
          <Chip tone="neutral" class="text-[11.5px]">{model}</Chip>
        {/each}
      </div>
    </div>
  {/if}

  <div class="flex flex-col gap-1.5">
    <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
      Machines
    </span>
    <div class="border-border/60 divide-border/50 flex flex-col divide-y rounded-lg border">
      {#each entry.hosts as host (host.machineName)}
        <ProviderDrawerHostRow
          {entry}
          {host}
          {busyKey}
          onConnect={handleConnectHost}
          onCancelOp={handleCancelHostOp}
          onInstall={handleInstallHost}
          onRepair={(h, comp, reset = false) => void handleRepairHost(h, comp, reset)}
          onUpdateCli={handleUpdateCliHost}
          onSelectProxyMachine={(machineName) => (runtimeMachineKey = machineName)}
          onRegionRecheck={handleRegionRecheckHost}
          onRecheck={handleRecheckHost}
          onSignOut={handleSignOutHost}
          onSignIn={openSignIn}
          {onEditCustom}
          {onRemoveCustom}
          {onUninstall}
        />
      {/each}
    </div>
  </div>

  {#if statusNote}
    <p class="text-[12px] text-[var(--color-text-2)]">{statusNote}</p>
  {/if}
  {#if actionError}
    <p class="text-destructive text-[12px]">{actionError}</p>
  {/if}

  {#if !entry.isCustom && selectedRuntimeHost}
    <div class="flex flex-col gap-3">
      {#if runtimeCandidateHosts.length > 1}
        <div class="flex flex-wrap items-center gap-1.5">
          {#each runtimeCandidateHosts as host (host.machineName)}
            <Button
              variant={selectedRuntimeHost.machineName === host.machineName ? 'secondary' : 'ghost'}
              size="xs"
              onclick={() => (runtimeMachineKey = host.machineName)}
            >
              {host.label}
            </Button>
          {/each}
        </div>
      {/if}

      {#if hostHasRuntimeAccess(selectedRuntimeHost) && selectedRuntimeHost.engineMachine}
        <ProviderRuntimeSection
          machine={selectedRuntimeHost.engineMachine}
          detectMachine={selectedRuntimeHost.isLocal ? '' : selectedRuntimeHost.machineName}
          provider={entry.id}
          providerName={entry.name}
          customPathMissing={selectedRuntimeHost.state === 'custom_path_missing'}
          onResetCustomPath={() => handleRepairHost(selectedRuntimeHost, 'all', true)}
        />
        {#if !selectedRuntimeHost.isLocal && entry.supportsProxy}
          <ProviderProxySection
            machine={selectedRuntimeHost.engineMachine}
            machineLabel={selectedRuntimeHost.label}
            provider={entry.id}
            providerName={entry.name}
          />
        {/if}
        <ProviderComponentsSection {entry} host={selectedRuntimeHost} />
      {:else if selectedRuntimeHost.state === 'installing'}
        <p class="text-[12px] text-[var(--color-text-3)]">
          Installing {entry.name} on {selectedRuntimeHost.label}… Runtime configuration will appear once installation finishes.
        </p>
      {/if}
    </div>
  {/if}

  {#if !entry.isCustom}
    <div class="border-border/60 flex flex-wrap items-center justify-between gap-2 border-t pt-2.5">
      <span class="text-[11.5px] text-[var(--color-text-3)]">
        Chat transcripts and project files are never deleted by provider removal.
      </span>
      {#if entry.provisioned && entry.hosts.length > 1 && onUninstall}
        <button
          type="button"
          class="text-[12px] font-medium text-rose-400 underline-offset-2 hover:underline"
          onclick={() => onUninstall({ entry, scope: 'provider_all', host: null })}
          data-testid={`uninstall-everywhere-btn-${entry.id}`}
        >
          Uninstall everywhere…
        </button>
      {/if}
    </div>
  {/if}
</div>

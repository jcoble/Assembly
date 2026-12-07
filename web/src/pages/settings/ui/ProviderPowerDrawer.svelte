<!--
  ProviderPowerDrawer.svelte — Expanded "Power Drawer" inside UnifiedProviderCard showing
  models, per-machine live progress & install/repair/sign-in/overflow controls,
  runtime paths & two-track Components & Updates gated on installation, and Uninstall everywhere.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import KeyRound from '@lucide/svelte/icons/key-round';
  import Laptop from '@lucide/svelte/icons/laptop';
  import LogIn from '@lucide/svelte/icons/log-in';
  import Pencil from '@lucide/svelte/icons/pencil';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import Wrench from '@lucide/svelte/icons/wrench';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { connectMachine, isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { notifyProviderSignedIn } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type {
    ProviderHostState,
    UnifiedProviderEntry,
    UnifiedProviderHost
  } from '../model/unifiedProviders';
  import ProviderComponentsSection from './ProviderComponentsSection.svelte';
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
  let actionError = $state('');

  function hostHasRuntimeAccess(host: UnifiedProviderHost): boolean {
    return host.isInstalled || (host.state === 'error' && Boolean(host.entityId));
  }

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

  function hostChipTone(state: ProviderHostState): 'good' | 'attention' | 'bad' | 'neutral' {
    if (state === 'signed_in' || state === 'ready') return 'good';
    if (
      state === 'needs_sign_in' ||
      state === 'detected' ||
      state === 'paused_sync' ||
      state === 'cli_outdated' ||
      state === 'custom_path_missing' ||
      state === 'region_blocked'
    ) {
      return 'attention';
    }
    if (
      state === 'cli_missing' ||
      state === 'adapter_missing' ||
      state === 'node_missing' ||
      state === 'error'
    ) {
      return 'bad';
    }
    return 'neutral';
  }

  function isHostOpRunning(host: UnifiedProviderHost): boolean {
    const s = host.op?.state;
    return s === 'queued' || s === 'running' || s === 'verifying';
  }

  function isHostOpFailed(host: UnifiedProviderHost): boolean {
    const s = host.op?.state;
    return s === 'failed' || s === 'blocked';
  }

  function canShowOverflowMenu(host: UnifiedProviderHost): boolean {
    if (entry.isCustom) return false;
    return host.isInstalled || host.state === 'error';
  }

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

  async function runHostAction(key: string, fn: (signal: AbortSignal) => Promise<void>): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = key;
    actionError = '';
    try {
      await fn(signal);
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        actionError = presentError(error).summary;
      }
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
  ): void {
    void runHostAction(`repair:${host.machineName}`, async (signal) => {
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
      await providerOpsStore.updateComponent(
        { machine: host.machineName, provider: entry.id, component: 'cli' },
        { signal }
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
        {@const opRunning = isHostOpRunning(host)}
        {@const opFailed = isHostOpFailed(host)}
        <div class="flex flex-col gap-2 px-3 py-2.5" data-testid={`provider-host-row-${entry.id}-${host.machineName}`}>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex min-w-0 items-center gap-2">
              {#if host.isLocal}
                <Laptop class="size-3.5 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
              {:else}
                <Server class="size-3.5 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
              {/if}
              <span class="text-[12.5px] font-medium">{host.label}</span>
              <Chip tone={hostChipTone(host.state)} class="text-[11px]">{host.stateLabel}</Chip>
              {#if host.isApiKey && host.api?.baseUrl}
                <span class="hidden max-w-[220px] truncate font-mono text-[11px] text-[var(--color-text-3)] sm:inline">
                  {host.api.baseUrl}
                </span>
              {:else if host.adapterLabel}
                <span class="hidden font-mono text-[11px] text-[var(--color-text-3)] sm:inline">
                  {host.adapterLabel}
                </span>
              {:else if host.cliVersion}
                <span class="hidden font-mono text-[11px] text-[var(--color-text-3)] sm:inline">
                  {host.cliVersion}
                </span>
              {/if}
            </div>

            <div class="flex items-center gap-1.5">
              {#if host.state === 'offline'}
                <Button
                  variant="secondary"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleConnectHost(host)}
                >
                  {#if busyKey === `connect:${host.machineName}`}
                    <WorkingSpinner size={11} />Connecting…
                  {:else}
                    Connect
                  {/if}
                </Button>
              {:else if opRunning && host.op}
                {#if host.op.cancellable}
                  <Button
                    variant="ghost"
                    size="xs"
                    disabled={busyKey !== null}
                    onclick={() => handleCancelHostOp(host)}
                  >
                    Cancel
                  </Button>
                {:else}
                  <span class="text-[11px] text-[var(--color-text-3)]">Finalizing…</span>
                {/if}
              {:else if host.state === 'not_installed' || host.state === 'paused_sync' || host.state === 'detected'}
                <Button
                  variant="default"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleInstallHost(host)}
                  data-testid={`install-host-btn-${entry.id}-${host.machineName}`}
                >
                  Install
                </Button>
              {:else if host.state === 'custom_path_missing'}
                <Button
                  variant="default"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleRepairHost(host, 'all', true)}
                >
                  <Wrench class="size-3" aria-hidden="true" />Reset to auto-detect
                </Button>
              {:else if host.state === 'cli_missing' || host.state === 'node_missing'}
                <Button
                  variant="destructive"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleRepairHost(host, 'cli')}
                >
                  <Wrench class="size-3" aria-hidden="true" />Reinstall CLI
                </Button>
              {:else if host.state === 'adapter_missing'}
                <Button
                  variant="destructive"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleRepairHost(host, 'adapter')}
                >
                  <Wrench class="size-3" aria-hidden="true" />Repair adapter
                </Button>
              {:else if host.state === 'cli_outdated'}
                <Button
                  variant="default"
                  size="xs"
                  disabled={busyKey !== null}
                  onclick={() => handleUpdateCliHost(host)}
                >
                  Update CLI
                </Button>
              {:else if host.state === 'region_blocked'}
                <Button
                  variant="secondary"
                  size="xs"
                  onclick={() => {
                    if (!host.isLocal && entry.supportsProxy) {
                      runtimeMachineKey = host.machineName;
                    } else {
                      workbenchNavigationStore.openFullFrame('settings', 'connections');
                    }
                  }}
                >
                  Enable US Proxy
                </Button>
              {:else if host.isInstalled}
                {#if host.isApiKey && onEditCustom}
                  <Button
                    variant={host.state === 'needs_sign_in' ? 'default' : 'secondary'}
                    size="xs"
                    onclick={() => onEditCustom(entry, host, true)}
                  >
                    <KeyRound class="size-3" aria-hidden="true" />
                    {host.hasKey ? 'Update key' : 'Set API key'}
                  </Button>
                {:else if host.supportsSignIn && host.engineMachine && host.entityId}
                  <Button
                    variant={host.state === 'needs_sign_in' ? 'default' : 'secondary'}
                    size="xs"
                    onclick={() => openSignIn(host)}
                  >
                    <LogIn class="size-3" aria-hidden="true" />
                    {host.state === 'signed_in' ? 'Sign in again' : 'Sign in'}
                  </Button>
                {/if}
                {#if host.isCustom && onEditCustom}
                  <Button
                    variant="ghost"
                    size="xs"
                    onclick={() => onEditCustom(entry, host, false)}
                    data-testid={`edit-provider-${entry.id}-${host.machineName}`}
                  >
                    <Pencil class="size-3" aria-hidden="true" />Edit
                  </Button>
                {/if}
                {#if host.isCustom && onRemoveCustom}
                  <Button
                    variant="ghost"
                    size="xs"
                    class="text-rose-400 hover:text-rose-300"
                    onclick={() => onRemoveCustom(entry, host)}
                    data-testid={`remove-provider-${entry.id}-${host.machineName}`}
                  >
                    <Trash2 class="size-3" aria-hidden="true" />Remove
                  </Button>
                {/if}
              {/if}

              {#if canShowOverflowMenu(host) && !opRunning}
                <DropdownMenu.Root>
                  <DropdownMenu.Trigger
                    class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-6 items-center justify-center rounded-md transition-colors"
                    aria-label={`${entry.name} actions on ${host.label}`}
                    data-testid={`host-more-btn-${entry.id}-${host.machineName}`}
                  >
                    <Ellipsis class="size-3.5" aria-hidden="true" />
                  </DropdownMenu.Trigger>
                  <DropdownMenu.Content align="end" class="w-auto min-w-[200px]">
                    <DropdownMenu.Item onSelect={() => handleRecheckHost(host)}>
                      <RefreshCw class="size-3.5" aria-hidden="true" />
                      Re-check on {host.label}
                    </DropdownMenu.Item>
                    <DropdownMenu.Item onSelect={() => handleRepairHost(host, 'all')}>
                      <Wrench class="size-3.5" aria-hidden="true" />
                      Reinstall components
                    </DropdownMenu.Item>
                    {#if onUninstall}
                      <DropdownMenu.Separator />
                      <DropdownMenu.Item
                        variant="destructive"
                        onSelect={() =>
                          onUninstall({ entry, scope: 'provider_machine', host })}
                      >
                        <Trash2 class="size-3.5" aria-hidden="true" />
                        Uninstall from {host.label}…
                      </DropdownMenu.Item>
                    {/if}
                  </DropdownMenu.Content>
                </DropdownMenu.Root>
              {/if}
            </div>
          </div>

          {#if opRunning && host.op}
            <div class="flex flex-col gap-1">
              <div class="flex items-center justify-between text-[11px] text-[var(--color-text-2)]">
                <span class="truncate">{host.op.stepText}</span>
                {#if host.op.percent !== null}
                  <span class="font-mono tabular-nums">{Math.round(host.op.percent)}%</span>
                {/if}
              </div>
              <div class="h-1 w-full overflow-hidden rounded-full bg-white/10">
                {#if host.op.percent !== null}
                  <div
                    class="bg-[var(--color-accent)] h-full rounded-full transition-[width] duration-150"
                    style:width={`${Math.max(0, Math.min(100, host.op.percent))}%`}
                  ></div>
                {:else}
                  <div class="host-step-indeterminate bg-[var(--color-accent)]/85 h-full rounded-full"></div>
                {/if}
              </div>
            </div>
          {:else if opFailed && host.op}
            <div class="flex flex-wrap items-center justify-between gap-2 rounded-md border border-rose-500/30 bg-rose-500/10 px-2.5 py-1.5 text-[11.5px]">
              <span class="text-rose-200">{host.op.errorDetail || host.op.stepText}</span>
              <div class="flex items-center gap-1.5">
                {#if host.op.errorCode === 'external_managed' || host.op.recoveryAction === 'external_managed'}
                  <Button variant="secondary" size="xs" onclick={() => handleRepairHost(host, 'cli')}>
                    Install managed CLI
                  </Button>
                {:else}
                  <Button variant="secondary" size="xs" onclick={() => handleInstallHost(host)}>
                    Retry
                  </Button>
                {/if}
                <Button
                  variant="ghost"
                  size="xs"
                  onclick={() => providerOpsStore.dismissOp(host.machineName, entry.id)}
                >
                  Dismiss
                </Button>
              </div>
            </div>
          {/if}
        </div>
      {/each}
    </div>
  </div>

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

<style>
  @keyframes hostStepSweep {
    0% {
      transform: translateX(-60%);
      width: 38%;
    }
    50% {
      transform: translateX(70%);
      width: 45%;
    }
    100% {
      transform: translateX(220%);
      width: 38%;
    }
  }

  .host-step-indeterminate {
    animation: hostStepSweep 1.25s ease-in-out infinite;
  }
</style>

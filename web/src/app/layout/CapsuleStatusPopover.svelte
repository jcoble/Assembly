<!--
  CapsuleStatusPopover.svelte — 368px Orb 2 dropdown anchored beneath the top-left morphing capsule.
  Combines:
    • Independent Track 2 (App + Remote Updates + Inline Safety Guard) & Track 1 (Auto-Tools strip)
    • Spotify-style Getting started (X/5) checklist + Hide / Show checklist restore
    • Live AI Subscriptions (concise [Use] / inline mini progress bar / [Repair] / [Sign in]) + Machines
  Zero timers, zero raw Promises, zero hardcoded provider-name branches.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Laptop from '@lucide/svelte/icons/laptop';
  import LogIn from '@lucide/svelte/icons/log-in';
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import X from '@lucide/svelte/icons/x';
  import { isMachineConnected, machineDirectoryStore, type MachineSummary } from '@/entities/machine';
  import { providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { addMachineModalStore } from '@/features/remote-connections';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '@/pages/settings';
  import {
    checkLocalDesktopUpdate,
    checkMachineUpdates,
    connectMachine,
    disconnectMachine,
    isSocketAbort
  } from '@/shared/api';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { openNativeNewSession } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import CapsuleOnboardingCard from './CapsuleOnboardingCard.svelte';
  import CapsuleUpdatesCard from './CapsuleUpdatesCard.svelte';
  import type { CapsuleState, OnboardingStepAction } from './capsuleModel';

  interface Props {
    capsule: CapsuleState;
    providers: readonly UnifiedProviderEntry[];
    onClose: () => void;
  }

  let { capsule, providers, onClose }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let activeTab = $state<'setup' | 'status'>('status');
  let tabInitialized = false;
  let busyKey = $state<string | null>(null);
  let statusMessage = $state('');
  let errorMessage = $state('');

  const step1Done = $derived(capsule.steps[0]?.done ?? false);
  const onboardingDismissed = $derived(
    preferencesStore.get(PREFERENCE_KEYS.onboardingDismissed) === true
  );
  const detectedUnprovisionedCount = $derived(
    providers.filter((p) => !p.provisioned && p.hasDetectedHost).length
  );
  const hasProviderAttention = $derived(
    providers.some(
      (p) =>
        !p.provisioned ||
        p.brokenAction ||
        p.summaryTone === 'attention' ||
        p.summaryTone === 'bad'
    )
  );
  const manageSettingsTarget = $derived(!step1Done || hasProviderAttention ? 'plugins' : 'connections');

  $effect(() => {
    if (!tabInitialized) {
      tabInitialized = true;
      activeTab =
        (!step1Done && capsule.showOnboarding) || capsule.signal === 'onboarding'
          ? 'setup'
          : 'status';
    } else if (!capsule.showOnboarding && activeTab === 'setup') {
      activeTab = 'status';
    }
  });

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );

  function dotColorClass(tone: UnifiedProviderEntry['summaryTone']): string {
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

  function runOnboardingAction(action: OnboardingStepAction): void {
    onClose();
    switch (action) {
      case 'providers':
        workbenchNavigationStore.openFullFrame('settings', 'plugins');
        break;
      case 'new_chat':
        workbenchNavigationStore.openFullFrame(null);
        openNativeNewSession();
        break;
      case 'open_tab':
        workbenchNavigationStore.openFullFrame(null);
        workbenchNavigationStore.openSecondaryTab('git-changes', 'Changes');
        break;
      case 'github':
        workbenchNavigationStore.openFullFrame('settings', 'connections');
        break;
      case 'add_remote':
        addMachineModalStore.open();
        break;
    }
  }

  async function handleHideOnboarding(): Promise<void> {
    try {
      await preferencesStore.set(PREFERENCE_KEYS.onboardingDismissed, true);
      activeTab = 'status';
    } catch {
      // Preference persistence errors are non-fatal.
    }
  }

  async function handleRestoreOnboarding(): Promise<void> {
    try {
      await preferencesStore.set(PREFERENCE_KEYS.onboardingDismissed, false);
      activeTab = 'setup';
    } catch {
      // Preference persistence errors are non-fatal.
    }
  }

  function openSignIn(entry: UnifiedProviderEntry, host: UnifiedProviderHost): void {
    if (!host.engineMachine || !host.entityId) return;
    onClose();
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

  async function handleQuickUse(entry: UnifiedProviderEntry): Promise<void> {
    if (busyKey !== null) return;
    const key = `use:${entry.id}`;
    const signal = scope.next();
    busyKey = key;
    errorMessage = '';
    try {
      await providerOpsStore.provision(
        { provider: entry.id, provisioned: true },
        { signal, autoOpenSignIn: true }
      );
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleQuickRepair(entry: UnifiedProviderEntry): Promise<void> {
    const cta = entry.headerCta;
    if (!cta || busyKey !== null) return;
    const key = `repair:${entry.id}`;
    const signal = scope.next();
    busyKey = key;
    errorMessage = '';
    try {
      if (cta.kind === 'reset_custom_path') {
        await providerOpsStore.install(
          { machine: cta.machineName, provider: entry.id, resetCustomPath: true },
          { signal }
        );
      } else if (cta.kind === 'repair') {
        await providerOpsStore.install(
          {
            machine: cta.machineName,
            provider: entry.id,
            component: cta.component,
            forceRepair: true
          },
          { signal }
        );
      } else if (cta.kind === 'enable_proxy') {
        onClose();
        workbenchNavigationStore.openFullFrame('settings', 'plugins');
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleCancelProviderInstall(entry: UnifiedProviderEntry): Promise<void> {
    const agg = entry.aggregateOp;
    if (!agg || agg.opIds.length === 0) return;
    const signal = scope.next();
    errorMessage = '';
    try {
      for (const host of entry.hosts) {
        if (host.op && host.op.cancellable) {
          await providerOpsStore.cancelOp(
            { opId: host.op.opId, machine: host.machineName },
            { signal }
          );
        }
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    }
  }

  async function handleToggleRemote(machine: MachineSummary, connect: boolean): Promise<void> {
    if (busyKey !== null) return;
    const key = `machine:${machine.name}`;
    const signal = scope.next();
    busyKey = key;
    errorMessage = '';
    try {
      if (connect) {
        const res = await connectMachine(machine.name, { signal });
        if (!signal.aborted && !isMachineConnected(res) && res.reason) {
          errorMessage = res.reason;
        }
      } else {
        await disconnectMachine(machine.name, { signal });
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleCheckUpdates(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = 'check-updates';
    statusMessage = '';
    errorMessage = '';
    try {
      await checkLocalDesktopUpdate({ signal });
      const connected = remoteMachines.filter(isMachineConnected);
      for (const remote of connected) {
        if (signal.aborted) return;
        await checkMachineUpdates(remote.name, { signal });
      }
      if (!signal.aborted) {
        await providerOpsStore.detectNow('', undefined, { signal });
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === 'check-updates') busyKey = null;
    }
  }
</script>

<div
  class="status-popover glass-popover"
  role="dialog"
  tabindex="-1"
  aria-label="Workspace status and setup"
  data-testid="capsule-status-popover"
  data-occludes-chat
  onpointerdown={(event) => event.stopPropagation()}
>
  <CapsuleUpdatesCard
    track2={capsule.track2}
    track1={capsule.track1}
    {busyKey}
    onBusyChange={(next) => (busyKey = next)}
    onMessage={(status, err) => {
      statusMessage = status;
      errorMessage = err;
    }}
  />

  <!-- Tab switcher while Getting Started is active -->
  {#if capsule.showOnboarding}
    <div class="border-border/60 border-b px-2.5 py-2">
      <div class="border-border/50 flex items-center gap-1 rounded-lg border bg-black/30 p-0.5">
        <button
          type="button"
          class="flex-1 rounded-md px-2.5 py-1.5 text-[12px] transition-colors {activeTab ===
          'setup'
            ? 'border border-white/15 bg-white/15 font-semibold text-[var(--color-text)] shadow-xs'
            : 'font-medium text-[var(--color-text-2)] hover:text-[var(--color-text)]'}"
          onclick={() => (activeTab = 'setup')}
        >
          Getting started · {capsule.completedSteps}/{capsule.totalSteps}
        </button>
        <button
          type="button"
          class="flex-1 rounded-md px-2.5 py-1.5 text-[12px] transition-colors {activeTab ===
          'status'
            ? 'border border-white/15 bg-white/15 font-semibold text-[var(--color-text)] shadow-xs'
            : 'font-medium text-[var(--color-text-2)] hover:text-[var(--color-text)]'}"
          onclick={() => (activeTab = 'status')}
        >
          Agents &amp; Machines
        </button>
      </div>
    </div>
  {/if}

  {#if activeTab === 'setup' && capsule.showOnboarding}
    <CapsuleOnboardingCard
      {capsule}
      onRunStep={runOnboardingAction}
      onHide={() => void handleHideOnboarding()}
      onViewStatus={() => (activeTab = 'status')}
    />
  {:else}
    <!-- Live AI Subscriptions & Machines View -->
    <div class="flex flex-col gap-3 p-3.5">
      <section class="flex flex-col gap-1.5">
        <div class="flex items-center justify-between px-0.5">
          <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
            AI Subscriptions
          </span>
          <button
            type="button"
            class="text-[11px] text-[var(--color-text-3)] transition-colors hover:text-[var(--color-text)]"
            onclick={() => {
              onClose();
              workbenchNavigationStore.openFullFrame('settings', 'plugins');
            }}
          >
            Manage
          </button>
        </div>

        {#if detectedUnprovisionedCount > 0 && !providerOpsStore.detectBannerDismissed}
          <div class="flex items-center justify-between gap-2 rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-1.5 text-[11.5px]">
            <span class="truncate font-semibold text-emerald-200">
              {detectedUnprovisionedCount} {detectedUnprovisionedCount === 1 ? 'tool' : 'tools'} detected
            </span>
            <button
              type="button"
              class="shrink-0 font-semibold text-emerald-400 hover:underline"
              onclick={() => {
                onClose();
                workbenchNavigationStore.openFullFrame('settings', 'plugins');
              }}
            >
              Review in Settings
            </button>
          </div>
        {/if}

        {#if providers.length === 0}
          <p class="px-1 py-1.5 text-[12px] text-[var(--color-text-3)]">
            {providerOpsStore.catalogLoaded
              ? 'No providers configured yet.'
              : `Scanning ${providerOpsStore.localMachineLabel}…`}
          </p>
        {:else}
          <div class="flex flex-col gap-1">
            {#each providers as entry (entry.id)}
              {@const signInHost = entry.needsSignInHost ?? entry.defaultSignInHost}
              {@const needsAuth =
                entry.provisioned &&
                entry.enabled &&
                !entry.brokenAction &&
                entry.supportsSignIn &&
                (Boolean(entry.needsSignInHost) ||
                  entry.hosts.every((h) => h.state !== 'signed_in'))}
              <div class="bg-secondary/35 flex flex-col gap-1.5 rounded-lg px-2.5 py-2">
                <div class="flex items-center justify-between gap-2">
                  <div class="flex min-w-0 items-center gap-2">
                    <ProviderIcon icon={entry.icon} size={15} />
                    <div class="flex min-w-0 flex-col">
                      <span class="truncate text-[13px] font-medium text-[var(--color-text)]">{entry.name}</span>
                      <span class="truncate text-[11.5px] text-[var(--color-text-2)]">
                        {entry.summaryText}
                      </span>
                    </div>
                  </div>

                  {#if entry.installing && entry.aggregateOp}
                    <div class="flex shrink-0 items-center gap-1.5">
                      <span class="font-mono text-[11px] font-semibold text-[var(--color-accent)]">
                        {entry.aggregateOp.percent !== null
                          ? `${entry.aggregateOp.percent}%`
                          : `${entry.aggregateOp.stepIndex}/${entry.aggregateOp.stepCount}`}
                      </span>
                      {#if entry.aggregateOp.cancellable}
                        <button
                          type="button"
                          class="text-[var(--color-text-3)] hover:text-[var(--color-text)]"
                          title="Cancel installation"
                          aria-label={`Cancel ${entry.name}`}
                          onclick={() => void handleCancelProviderInstall(entry)}
                        >
                          <X class="size-3.5" aria-hidden="true" />
                        </button>
                      {/if}
                    </div>
                  {:else if !entry.provisioned}
                    <Button
                      variant={entry.hasDetectedHost ? 'default' : 'secondary'}
                      size="xs"
                      disabled={busyKey !== null}
                      onclick={() => void handleQuickUse(entry)}
                    >
                      Use
                    </Button>
                  {:else if entry.brokenAction && entry.headerCta}
                    <Button
                      variant={entry.headerCta.kind === 'reset_custom_path' ? 'secondary' : 'destructive'}
                      size="xs"
                      disabled={busyKey !== null}
                      onclick={() => void handleQuickRepair(entry)}
                    >
                      Repair
                    </Button>
                  {:else if needsAuth && signInHost?.engineMachine && signInHost.entityId}
                    <Button
                      variant={entry.needsSignInHost ? 'default' : 'secondary'}
                      size="xs"
                      onclick={() => openSignIn(entry, signInHost)}
                    >
                      <LogIn class="size-3" aria-hidden="true" />Sign in
                    </Button>
                  {:else if !entry.enabled}
                    <span class="text-[11px] text-[var(--color-text-3)]">Off</span>
                  {:else}
                    <span
                      class="size-2 shrink-0 rounded-full {dotColorClass(entry.summaryTone)}"
                      title={entry.summaryText}
                    ></span>
                  {/if}
                </div>

                {#if entry.installing && entry.aggregateOp}
                  {@const barPct =
                    entry.aggregateOp.percent !== null
                      ? entry.aggregateOp.percent
                      : Math.round((entry.aggregateOp.stepIndex / entry.aggregateOp.stepCount) * 100)}
                  <div class="bg-border/60 h-1 w-full overflow-hidden rounded-full">
                    <div
                      class="h-full rounded-full bg-[var(--color-accent)] transition-[width] duration-150"
                      style:width={`${Math.max(4, Math.min(100, barPct))}%`}
                    ></div>
                  </div>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
      </section>

      <section class="flex flex-col gap-1.5">
        <div class="flex items-center justify-between px-0.5">
          <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
            Machines
          </span>
          <button
            type="button"
            class="inline-flex items-center gap-1 text-[11px] font-medium text-[var(--color-text-2)] transition-colors hover:text-[var(--color-text)]"
            onclick={() => {
              onClose();
              addMachineModalStore.open();
            }}
          >
            <Plus class="size-3" aria-hidden="true" />Add remote
          </button>
        </div>

        <div class="flex flex-col gap-1">
          <div class="bg-secondary/35 flex items-center justify-between gap-2 rounded-lg px-2.5 py-2">
            <div class="flex items-center gap-2">
              <Laptop class="size-3.5 text-[var(--color-text-2)]" aria-hidden="true" />
              <span class="text-[12.5px] font-medium">{providerOpsStore.localMachineLabel}</span>
            </div>
            <span class="flex items-center gap-1.5 text-[11px] text-emerald-400">
              <span class="size-1.5 rounded-full bg-emerald-400"></span>Local
            </span>
          </div>

          {#each remoteMachines as machine (machine.name)}
            {@const connected = isMachineConnected(machine)}
            <div class="bg-secondary/35 flex items-center justify-between gap-2 rounded-lg px-2.5 py-2">
              <div class="flex min-w-0 items-center gap-2">
                <Server class="size-3.5 shrink-0 text-[var(--color-text-2)]" aria-hidden="true" />
                <div class="flex min-w-0 flex-col">
                  <span class="truncate text-[13px] font-medium text-[var(--color-text)]">{machine.name}</span>
                  <span class="truncate text-[12px] text-[var(--color-text-2)]">
                    {connected ? 'Connected' : machine.reason ? 'Offline' : 'Disconnected'}
                  </span>
                </div>
              </div>
              <Switch
                size="sm"
                checked={connected}
                disabled={busyKey === `machine:${machine.name}`}
                aria-label={`${connected ? 'Disconnect' : 'Connect'} ${machine.name}`}
                onCheckedChange={(next) => void handleToggleRemote(machine, next)}
              />
            </div>
          {/each}
        </div>
      </section>

      {#if statusMessage}
        <p class="text-[12px] text-[var(--color-text-2)]">{statusMessage}</p>
      {/if}
      {#if errorMessage}
        <p class="text-destructive text-[12px]">{errorMessage}</p>
      {/if}

      <div class="border-border/50 flex items-center justify-between gap-2 border-t pt-2.5">
        <button
          type="button"
          class="text-[12px] font-medium text-[var(--color-text-2)] transition-colors hover:text-[var(--color-text)]"
          onclick={() => {
            onClose();
            workbenchNavigationStore.openFullFrame('settings', manageSettingsTarget);
          }}
        >
          Manage in Settings →
        </button>

        {#if onboardingDismissed && capsule.completedSteps < capsule.totalSteps}
          <button
            type="button"
            class="text-[11.5px] text-[var(--color-text-2)] transition-colors hover:text-[var(--color-text)]"
            onclick={() => void handleRestoreOnboarding()}
          >
            Show checklist ({capsule.completedSteps}/{capsule.totalSteps})
          </button>
        {:else}
          <button
            type="button"
            class="inline-flex items-center gap-1 text-[11.5px] text-[var(--color-text-3)] transition-colors hover:text-[var(--color-text)]"
            disabled={busyKey !== null || capsule.track2.downloading}
            title="Check for updates across this computer and remotes"
            onclick={() => void handleCheckUpdates()}
          >
            {#if busyKey === 'check-updates'}
              <WorkingSpinner size={11} />Checking…
            {:else}
              <RefreshCw class="size-3" aria-hidden="true" />Check updates
            {/if}
          </button>
        {/if}
      </div>
    </div>
  {/if}
</div>

<style>
  .status-popover {
    position: fixed;
    top: calc(var(--top-bar-height) + 6px);
    left: 12px;
    width: min(368px, calc(100vw - 24px));
    max-height: calc(100vh - var(--top-bar-height) - 42px);
    overflow-y: auto;
    border-radius: var(--radius-lg);
    z-index: 95;
  }
</style>

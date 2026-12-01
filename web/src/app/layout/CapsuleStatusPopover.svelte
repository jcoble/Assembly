<!--
  CapsuleStatusPopover.svelte — Orb 2 dropdown anchored beneath the top-left morphing capsule.
  Combines:
    • Conditional one-button Update banner (Download progress / Restart to update / Update all)
    • Spotify-style Getting started (X/5) checklist with circular progress ring & Hide button
    • Live AI Subscriptions (1-click inline Sign in) + Machines (1-click Connect / + Add remote)
  Zero timers, zero raw Promises, zero hardcoded provider-name branches.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ArrowDownToLine from '@lucide/svelte/icons/arrow-down-to-line';
  import Laptop from '@lucide/svelte/icons/laptop';
  import LogIn from '@lucide/svelte/icons/log-in';
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import X from '@lucide/svelte/icons/x';
  import { isMachineConnected, machineDirectoryStore, type MachineSummary } from '@/entities/machine';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { addMachineModalStore } from '@/features/remote-connections';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '@/pages/settings';
  import {
    cancelMachineUpdates,
    checkLocalDesktopUpdate,
    connectMachine,
    disconnectMachine,
    installMachineUpdate,
    isSocketAbort,
    restartUpdatedProviders,
    startMachineUpdates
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

  $effect(() => {
    if (!tabInitialized) {
      tabInitialized = true;
      activeTab = capsule.signal === 'onboarding' ? 'setup' : 'status';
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
        openNativeNewSession(null);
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

  async function handleUpdateAll(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = 'update';
    statusMessage = '';
    errorMessage = '';
    try {
      if (capsule.update.restartReady) {
        const res = await restartUpdatedProviders({ signal });
        if (!signal.aborted) {
          statusMessage = res.started ? 'Restarting Assembly…' : 'Waiting for active sessions to finish.';
        }
        return;
      }
      const res = await startMachineUpdates({ signal });
      if (signal.aborted) return;
      if (res.started) {
        statusMessage = 'Started updating…';
        return;
      }
      let startedAny = false;
      for (const remoteName of capsule.update.behindRemoteNames) {
        if (signal.aborted) return;
        const remoteRes = await installMachineUpdate(remoteName, { signal });
        if (remoteRes.started) startedAny = true;
      }
      if (!signal.aborted) {
        statusMessage = startedAny
          ? `Updating ${capsule.update.behindRemoteNames.join(', ')}…`
          : 'No automatic release update available from this dev checkout.';
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === 'update') busyKey = null;
    }
  }

  async function handleCancelUpdate(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = 'cancel-update';
    try {
      await cancelMachineUpdates({ signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyKey === 'cancel-update') busyKey = null;
    }
  }

  async function handleCheckUpdates(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    busyKey = 'check-updates';
    errorMessage = '';
    try {
      await checkLocalDesktopUpdate({ signal });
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
  <!-- Conditional Update Banner -->
  {#if capsule.update.updating}
    <div class="border-border/60 bg-secondary/45 flex flex-col gap-2 border-b px-3.5 py-3">
      <div class="flex items-center justify-between gap-2">
        <span class="flex items-center gap-2 text-[12.5px] font-semibold">
          <WorkingSpinner size={12} />
          Updating Assembly{capsule.update.percent !== null ? ` · ${capsule.update.percent}%` : '…'}
        </span>
        {#if capsule.update.cancellable}
          <Button
            variant="ghost"
            size="xs"
            disabled={busyKey !== null}
            onclick={() => void handleCancelUpdate()}
          >
            <X class="size-3" aria-hidden="true" />Cancel
          </Button>
        {/if}
      </div>
      {#if capsule.update.percent !== null}
        <div class="bg-border/60 h-1.5 w-full overflow-hidden rounded-full">
          <div
            class="h-full rounded-full bg-emerald-400 transition-[width] duration-150"
            style:width={`${capsule.update.percent}%`}
          ></div>
        </div>
      {/if}
      {#if capsule.update.note}
        <p class="text-[11.5px] text-[var(--color-text-3)]">{capsule.update.note}</p>
      {/if}
    </div>
  {:else if capsule.update.actionable}
    <div class="border-border/60 bg-emerald-500/12 flex items-center justify-between gap-2.5 border-b px-3.5 py-3">
      <div class="flex min-w-0 flex-col gap-0.5">
        <span class="text-[13px] font-semibold text-[var(--color-text)]">
          {capsule.update.headline}
        </span>
        <span class="text-[12px] leading-[1.35] text-[var(--color-text-2)]">
          {capsule.update.detail}
        </span>
      </div>
      <Button
        variant="default"
        size="xs"
        disabled={busyKey !== null}
        onclick={() => void handleUpdateAll()}
      >
        <ArrowDownToLine class="size-3" aria-hidden="true" />
        {capsule.update.restartReady ? 'Restart' : 'Update all'}
      </Button>
    </div>
  {/if}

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

        {#if providers.length === 0}
          <p class="px-1 py-1.5 text-[12px] text-[var(--color-text-3)]">
            No providers detected yet.
          </p>
        {:else}
          <div class="flex flex-col gap-1">
            {#each providers as entry (entry.id)}
              {@const signInHost = entry.needsSignInHost ?? entry.defaultSignInHost}
              {@const needsAuth =
                entry.enabled &&
                (Boolean(entry.needsSignInHost) ||
                  entry.hosts.every((h) => h.state !== 'signed_in'))}
              <div class="bg-secondary/35 flex items-center justify-between gap-2 rounded-lg px-2.5 py-2">
                <div class="flex min-w-0 items-center gap-2">
                  <ProviderIcon icon={entry.icon} size={15} />
                  <div class="flex min-w-0 flex-col">
                    <span class="truncate text-[13px] font-medium text-[var(--color-text)]">{entry.name}</span>
                    <span class="truncate text-[12px] text-[var(--color-text-2)]">
                      {entry.summaryText}
                    </span>
                  </div>
                </div>

                {#if needsAuth && signInHost?.engineMachine && signInHost.entityId}
                  <Button
                    variant={entry.needsSignInHost ? 'default' : 'secondary'}
                    size="xs"
                    onclick={() => openSignIn(entry, signInHost)}
                  >
                    <LogIn class="size-3" aria-hidden="true" />Sign in
                  </Button>
                {:else}
                  <span
                    class="size-2 shrink-0 rounded-full {dotColorClass(entry.summaryTone)}"
                    title={entry.summaryText}
                  ></span>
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
              <span class="text-[12.5px] font-medium">This Mac</span>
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

      <div class="border-border/50 flex items-center justify-between border-t pt-2.5">
        <button
          type="button"
          class="text-[12px] font-medium text-[var(--color-text-2)] transition-colors hover:text-[var(--color-text)]"
          onclick={() => {
            onClose();
            workbenchNavigationStore.openFullFrame('settings', 'connections');
          }}
        >
          Manage in Settings →
        </button>

        <button
          type="button"
          class="inline-flex items-center gap-1 text-[11.5px] text-[var(--color-text-3)] transition-colors hover:text-[var(--color-text)]"
          disabled={busyKey !== null || capsule.update.updating}
          title="Check for updates"
          onclick={() => void handleCheckUpdates()}
        >
          {#if busyKey === 'check-updates'}
            <WorkingSpinner size={11} />Checking…
          {:else}
            <RefreshCw class="size-3" aria-hidden="true" />Check updates
          {/if}
        </button>
      </div>
    </div>
  {/if}
</div>

<style>
  .status-popover {
    position: fixed;
    top: calc(var(--top-bar-height) + 6px);
    left: 12px;
    width: min(332px, calc(100vw - 24px));
    max-height: calc(100vh - var(--top-bar-height) - 42px);
    overflow-y: auto;
    border-radius: var(--radius-lg);
    z-index: 95;
  }
</style>

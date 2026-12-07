<!--
  ProviderDrawerHostRow.svelte — Single machine row inside `ProviderPowerDrawer` with live
  install progress, repair/update/region-blocked CTAs, standalone Sign out, Sign in, and overflow actions.
-->
<script lang="ts">
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import KeyRound from '@lucide/svelte/icons/key-round';
  import Laptop from '@lucide/svelte/icons/laptop';
  import LogIn from '@lucide/svelte/icons/log-in';
  import LogOut from '@lucide/svelte/icons/log-out';
  import Pencil from '@lucide/svelte/icons/pencil';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import Wrench from '@lucide/svelte/icons/wrench';
  import { providerOpsStore } from '@/entities/provider';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    canShowHostOverflowMenu,
    hostChipTone,
    isHostOpFailed,
    isHostOpRunning,
    isHostSignedIn,
    regionBlockedGuidance
  } from '../model/providerHostActions';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '../model/unifiedProviders';
  import type { ProviderUninstallRequest } from './ProviderUninstallModal.svelte';

  interface Props {
    entry: UnifiedProviderEntry;
    host: UnifiedProviderHost;
    busyKey: string | null;
    onConnect: (host: UnifiedProviderHost) => void;
    onCancelOp: (host: UnifiedProviderHost) => void;
    onInstall: (host: UnifiedProviderHost) => void;
    onRepair: (
      host: UnifiedProviderHost,
      component: 'cli' | 'adapter' | 'all',
      resetCustomPath?: boolean
    ) => void;
    onUpdateCli: (host: UnifiedProviderHost) => void;
    onSelectProxyMachine: (machineName: string) => void;
    onRegionRecheck: (host: UnifiedProviderHost) => void;
    onRecheck: (host: UnifiedProviderHost) => void;
    onSignOut: (host: UnifiedProviderHost) => void;
    onSignIn: (host: UnifiedProviderHost) => void;
    onEditCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost, focusKey: boolean) => void;
    onRemoveCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost) => void;
    onUninstall?: (request: ProviderUninstallRequest) => void;
  }

  let {
    entry,
    host,
    busyKey,
    onConnect,
    onCancelOp,
    onInstall,
    onRepair,
    onUpdateCli,
    onSelectProxyMachine,
    onRegionRecheck,
    onRecheck,
    onSignOut,
    onSignIn,
    onEditCustom,
    onRemoveCustom,
    onUninstall
  }: Props = $props();

  const opRunning = $derived(isHostOpRunning(host));
  const opFailed = $derived(isHostOpFailed(host));
</script>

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
        <Button variant="secondary" size="xs" disabled={busyKey !== null} onclick={() => onConnect(host)}>
          {#if busyKey === `connect:${host.machineName}`}
            <WorkingSpinner size={11} />Connecting…
          {:else}
            Connect
          {/if}
        </Button>
      {:else if opRunning && host.op}
        {#if host.op.cancellable}
          <Button variant="ghost" size="xs" disabled={busyKey !== null} onclick={() => onCancelOp(host)}>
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
          onclick={() => onInstall(host)}
          data-testid={`install-host-btn-${entry.id}-${host.machineName}`}
        >
          Install
        </Button>
      {:else if host.state === 'custom_path_missing'}
        <Button variant="default" size="xs" disabled={busyKey !== null} onclick={() => onRepair(host, 'all', true)}>
          <Wrench class="size-3" aria-hidden="true" />Reset to auto-detect
        </Button>
      {:else if host.state === 'cli_missing' || host.state === 'node_missing'}
        <Button variant="destructive" size="xs" disabled={busyKey !== null} onclick={() => onRepair(host, 'cli')}>
          <Wrench class="size-3" aria-hidden="true" />Reinstall CLI
        </Button>
      {:else if host.state === 'adapter_missing'}
        <Button variant="destructive" size="xs" disabled={busyKey !== null} onclick={() => onRepair(host, 'adapter')}>
          <Wrench class="size-3" aria-hidden="true" />Repair adapter
        </Button>
      {:else if host.state === 'cli_outdated'}
        <Button variant="default" size="xs" disabled={busyKey !== null} onclick={() => onUpdateCli(host)}>
          Update CLI
        </Button>
      {:else if host.state === 'region_blocked'}
        {@const regionGuide = regionBlockedGuidance(entry, host)}
        {#if regionGuide.canConfigureProxy}
          <Button
            variant="secondary"
            size="xs"
            onclick={() => onSelectProxyMachine(host.machineName)}
            data-testid={`host-enable-proxy-${entry.id}-${host.machineName}`}
          >
            {regionGuide.ctaLabel}
          </Button>
        {:else}
          <Button
            variant="secondary"
            size="xs"
            disabled={busyKey !== null}
            onclick={() => onRegionRecheck(host)}
            data-testid={`host-region-recheck-${entry.id}-${host.machineName}`}
          >
            {regionGuide.ctaLabel}
          </Button>
        {/if}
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
          {#if isHostSignedIn(host)}
            <Button
              variant="ghost"
              size="xs"
              disabled={busyKey !== null}
              onclick={() => onSignOut(host)}
              data-testid={`sign-out-host-${entry.id}-${host.machineName}`}
            >
              {#if busyKey === `signout:${host.machineName}`}
                <WorkingSpinner size={11} />Signing out…
              {:else}
                <LogOut class="size-3" aria-hidden="true" />
                Sign out
              {/if}
            </Button>
          {/if}
          <Button
            variant={host.state === 'needs_sign_in' ? 'default' : 'secondary'}
            size="xs"
            disabled={busyKey !== null}
            onclick={() => onSignIn(host)}
          >
            <LogIn class="size-3" aria-hidden="true" />
            {isHostSignedIn(host) ? 'Sign in again' : 'Sign in'}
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

      {#if canShowHostOverflowMenu(entry, host) && !opRunning}
        <DropdownMenu.Root>
          <DropdownMenu.Trigger
            class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-6 items-center justify-center rounded-md transition-colors"
            aria-label={`${entry.name} actions on ${host.label}`}
            data-testid={`host-more-btn-${entry.id}-${host.machineName}`}
          >
            <Ellipsis class="size-3.5" aria-hidden="true" />
          </DropdownMenu.Trigger>
          <DropdownMenu.Content align="end" class="w-auto min-w-[200px]">
            <DropdownMenu.Item onSelect={() => onRecheck(host)}>
              <RefreshCw class="size-3.5" aria-hidden="true" />
              Re-check on {host.label}
            </DropdownMenu.Item>
            {#if isHostSignedIn(host)}
              <DropdownMenu.Item onSelect={() => onSignOut(host)}>
                <LogOut class="size-3.5" aria-hidden="true" />
                Sign out on {host.label}
              </DropdownMenu.Item>
            {/if}
            <DropdownMenu.Item onSelect={() => onRepair(host, 'all')}>
              <Wrench class="size-3.5" aria-hidden="true" />
              Reinstall components
            </DropdownMenu.Item>
            {#if onUninstall}
              <DropdownMenu.Separator />
              <DropdownMenu.Item
                variant="destructive"
                onSelect={() => onUninstall({ entry, scope: 'provider_machine', host })}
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
          <Button variant="secondary" size="xs" onclick={() => onRepair(host, 'cli')}>
            Install managed CLI
          </Button>
        {:else}
          <Button variant="secondary" size="xs" onclick={() => onInstall(host)}>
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
  {:else if host.state === 'region_blocked'}
    <p class="rounded-md border border-amber-400/25 bg-amber-500/8 px-2.5 py-1.5 text-[11.5px] text-[var(--color-text-2)]">
      {regionBlockedGuidance(entry, host).message}
    </p>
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

<!--
  UnifiedProviderCard.svelte — Tactile 64px "Subscription Deck" card for one AI provider
  across This Mac + all remotes. Default surface is 100% jargon-free (one switch + 1-click Sign in
  or Set API key); clicking the disclosure chevron opens the Power Drawer (models, per-machine
  status, custom Edit/Remove controls, or managed runtime paths & updates for built-ins).
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import KeyRound from '@lucide/svelte/icons/key-round';
  import Laptop from '@lucide/svelte/icons/laptop';
  import LogIn from '@lucide/svelte/icons/log-in';
  import Pencil from '@lucide/svelte/icons/pencil';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import Trash2 from '@lucide/svelte/icons/trash-2';
  import { providerDirectoryStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { ProviderCliUpdateControl, ProviderUpdateControl } from '@/features/provider-updates';
  import { connectMachine, isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { notifyProviderSignedIn } from '@/shared/native-host';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '../model/unifiedProviders';
  import ProviderProxySection from './ProviderProxySection.svelte';
  import ProviderRuntimeSection from './ProviderRuntimeSection.svelte';

  interface Props {
    entry: UnifiedProviderEntry;
    onEditCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost, focusKey: boolean) => void;
    onRemoveCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost) => void;
  }

  let { entry, onEditCustom, onRemoveCustom }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));
  let expanded = $state(false);
  let runtimeMachineKey = $state<string | null>(null);
  let busyKey = $state<string | null>(null);
  let actionError = $state('');

  const connectedEngineHosts = $derived(
    entry.hosts.filter((host) => Boolean(host.engineMachine))
  );

  const selectedRuntimeHost = $derived<UnifiedProviderHost | null>(
    connectedEngineHosts.find((host) => host.machineName === runtimeMachineKey) ??
      connectedEngineHosts[0] ??
      null
  );

  const showApiKeyCta = $derived(
    entry.enabled && entry.isApiKey && Boolean(entry.needsApiKeyHost)
  );

  const showSignInCta = $derived.by(() => {
    if (!entry.enabled || entry.isApiKey || !entry.supportsSignIn) return false;
    if (entry.needsSignInHost) return true;
    const local = entry.hosts.find((host) => host.isLocal && host.supportsSignIn);
    if (local && local.state !== 'signed_in' && local.engineMachine && local.entityId) {
      return true;
    }
    return false;
  });

  const signInCtaTarget = $derived(entry.needsSignInHost ?? entry.defaultSignInHost);

  const signInCtaLabel = $derived.by(() => {
    if (!signInCtaTarget) return 'Sign in';
    if (!signInCtaTarget.isLocal) return `Sign in on ${signInCtaTarget.label}`;
    return 'Sign in';
  });

  const customBadgeLabel = $derived.by(() => {
    if (entry.isApiKey) return 'API key';
    if (!entry.isCustom) return null;
    return entry.acpVersion ? `Custom ACP v${entry.acpVersion}` : 'Custom ACP';
  });

  function toneDotClass(tone: UnifiedProviderEntry['summaryTone']): string {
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

  function hostChipTone(state: UnifiedProviderHost['state']): 'good' | 'attention' | 'bad' | 'neutral' {
    switch (state) {
      case 'signed_in':
        return 'good';
      case 'needs_sign_in':
        return 'attention';
      case 'error':
        return 'bad';
      default:
        return 'neutral';
    }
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

  async function handleToggle(next: boolean): Promise<void> {
    actionError = '';
    try {
      await providerDirectoryStore.setEnabled(entry.id, next);
      if (next) {
        for (const host of entry.hosts) {
          if (host.engineMachine && host.entityId) {
            void providerDirectoryStore.ensureChecked({
              entityId: host.entityId,
              machine: host.engineMachine,
              record: host.record
            });
          }
        }
      }
    } catch (error) {
      if (!isSocketAbort(error)) {
        actionError = presentError(error).summary;
      }
    }
  }

  async function handleRecheckHost(host: UnifiedProviderHost): Promise<void> {
    if (!host.engineMachine || !host.entityId || busyKey !== null) return;
    const key = `recheck:${host.machineName}`;
    const signal = scope.next();
    busyKey = key;
    actionError = '';
    try {
      await providerDirectoryStore.checkProvider({
        entityId: host.entityId,
        machine: host.engineMachine,
        expectedVersion: host.record?.version ?? 0,
        signal
      });
      if (!signal.aborted) notifyProviderSignedIn();
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        actionError = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleConnectHost(host: UnifiedProviderHost): Promise<void> {
    if (host.isLocal || busyKey !== null) return;
    const key = `connect:${host.machineName}`;
    const signal = scope.next();
    busyKey = key;
    actionError = '';
    try {
      await connectMachine(host.machineName, { signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        actionError = presentError(error).summary;
      }
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }
</script>

<div
  class="border-border/70 bg-card/70 overflow-hidden rounded-xl border transition-colors {entry.enabled
    ? ''
    : 'opacity-70'}"
  data-testid={`unified-provider-${entry.id}`}
>
  <!-- Casual 64px surface -->
  <div class="flex items-center justify-between gap-3 px-4 py-3.5">
    <button
      type="button"
      class="flex min-w-0 flex-1 items-center gap-3 text-left"
      aria-expanded={expanded}
      onclick={() => (expanded = !expanded)}
    >
      <ProviderIcon icon={entry.icon} size={18} />
      <div class="flex min-w-0 flex-1 flex-col gap-0.5">
        <div class="flex items-center gap-2">
          <span class="truncate text-[14px] font-semibold">{entry.name}</span>
          {#if customBadgeLabel}
            <Chip tone="neutral" class="text-[10.5px]" data-testid={`provider-origin-badge-${entry.id}`}>
              {customBadgeLabel}
            </Chip>
          {/if}
          <span
            class="size-2 shrink-0 rounded-full {toneDotClass(entry.summaryTone)}"
            aria-hidden="true"
          ></span>
        </div>
        <span class="truncate text-[12.5px] text-[var(--color-text-2)]">
          {entry.summaryText}
        </span>
      </div>
    </button>

    <div class="flex shrink-0 items-center gap-2.5">
      {#if showApiKeyCta && entry.needsApiKeyHost && onEditCustom}
        <Button
          variant="default"
          size="sm"
          onclick={() => onEditCustom(entry, entry.needsApiKeyHost!, true)}
          data-testid={`set-api-key-cta-${entry.id}`}
        >
          <KeyRound class="size-3.5" aria-hidden="true" />
          Set API key
        </Button>
      {:else if showSignInCta && signInCtaTarget}
        <Button
          variant={entry.needsSignInHost ? 'default' : 'secondary'}
          size="sm"
          onclick={() => openSignIn(signInCtaTarget)}
        >
          <LogIn class="size-3.5" aria-hidden="true" />
          {signInCtaLabel}
        </Button>
      {/if}

      <Switch
        checked={entry.enabled}
        aria-label={`Enable ${entry.name}`}
        onCheckedChange={(checked) => void handleToggle(checked)}
      />

      <button
        type="button"
        class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-7 items-center justify-center rounded-lg transition-colors"
        aria-label={expanded ? `Hide ${entry.name} details` : `Configure ${entry.name}`}
        aria-expanded={expanded}
        title={expanded ? 'Hide details' : 'Models, machines & advanced paths'}
        onclick={() => (expanded = !expanded)}
      >
        {#if expanded}
          <ChevronDown class="size-4" aria-hidden="true" />
        {:else}
          <ChevronRight class="size-4" aria-hidden="true" />
        {/if}
      </button>
    </div>
  </div>

  {#if actionError}
    <p class="text-destructive px-4 pb-2.5 text-[12px]">{actionError}</p>
  {/if}

  <!-- 1-Click Power Drawer (collapsed by default) -->
  {#if expanded}
    <div class="border-border/60 bg-background/40 flex flex-col gap-4 border-t px-4 py-3.5">
      <!-- Models -->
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

      <!-- Per-machine status & actions -->
      <div class="flex flex-col gap-1.5">
        <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
          Machines
        </span>
        <div class="border-border/60 divide-border/50 flex flex-col divide-y rounded-lg border">
          {#each entry.hosts as host (host.machineName)}
            <div class="flex flex-wrap items-center justify-between gap-2 px-3 py-2">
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
                {/if}
              </div>

              <div class="flex items-center gap-1.5">
                {#if host.state === 'offline'}
                  <Button
                    variant="secondary"
                    size="xs"
                    disabled={busyKey !== null}
                    onclick={() => void handleConnectHost(host)}
                  >
                    {#if busyKey === `connect:${host.machineName}`}
                      <WorkingSpinner size={11} />Connecting…
                    {:else}
                      Connect
                    {/if}
                  </Button>
                {:else if host.engineMachine && host.entityId}
                  <Button
                    variant="ghost"
                    size="xs"
                    disabled={busyKey !== null || host.state === 'checking'}
                    onclick={() => void handleRecheckHost(host)}
                  >
                    {#if busyKey === `recheck:${host.machineName}` || host.state === 'checking'}
                      <WorkingSpinner size={11} />Checking…
                    {:else}
                      <RefreshCw class="size-3" aria-hidden="true" />Re-check
                    {/if}
                  </Button>
                  {#if host.isApiKey && onEditCustom}
                    <Button
                      variant={host.state === 'needs_sign_in' ? 'default' : 'secondary'}
                      size="xs"
                      onclick={() => onEditCustom(entry, host, true)}
                    >
                      <KeyRound class="size-3" aria-hidden="true" />
                      {host.hasKey ? 'Update key' : 'Set API key'}
                    </Button>
                  {:else if host.supportsSignIn}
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
              </div>
            </div>
          {/each}
        </div>
      </div>

      <!-- Managed built-in runtime paths & updates (hidden for custom/API providers) -->
      {#if !entry.isCustom && selectedRuntimeHost?.engineMachine}
        <div class="flex flex-col gap-3">
          {#if connectedEngineHosts.length > 1}
            <div class="flex flex-wrap items-center gap-1.5">
              {#each connectedEngineHosts as host (host.machineName)}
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
          <ProviderRuntimeSection
            machine={selectedRuntimeHost.engineMachine}
            provider={entry.id}
            providerName={entry.name}
          />
          {#if !selectedRuntimeHost.isLocal}
            <ProviderProxySection
              machine={selectedRuntimeHost.engineMachine}
              machineLabel={selectedRuntimeHost.label}
              provider={entry.id}
              providerName={entry.name}
            />
          {/if}
          <div class="border-border/60 flex flex-col gap-2.5 border-t pt-3">
            <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
              Updates ({selectedRuntimeHost.label})
            </span>
            {#key selectedRuntimeHost.machineName}
              <ProviderUpdateControl
                profileId={selectedRuntimeHost.isLocal ? undefined : selectedRuntimeHost.machineName}
                machineName={selectedRuntimeHost.label}
                providerId={entry.id}
              />
              <ProviderCliUpdateControl
                profileId={selectedRuntimeHost.isLocal ? undefined : selectedRuntimeHost.machineName}
                machineName={selectedRuntimeHost.label}
                providerId={entry.id}
              />
            {/key}
          </div>
        </div>
      {/if}
    </div>
  {/if}
</div>

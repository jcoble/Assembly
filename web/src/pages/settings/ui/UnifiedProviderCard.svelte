<!--
  UnifiedProviderCard.svelte — Tactile "Subscription Deck" card for one AI provider across
  the local computer + all remotes. Shows calm "Use <Provider>" when unprovisioned, live
  progress strip while installing, one chat-visibility <Switch> + action CTA once provisioned,
  and an expandable Power Drawer for machines, runtime paths, components, and uninstall.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Copy from '@lucide/svelte/icons/copy';
  import Download from '@lucide/svelte/icons/download';
  import Globe from '@lucide/svelte/icons/globe';
  import KeyRound from '@lucide/svelte/icons/key-round';
  import LogIn from '@lucide/svelte/icons/log-in';
  import LogOut from '@lucide/svelte/icons/log-out';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Wrench from '@lucide/svelte/icons/wrench';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { isSocketAbort, signOutProvider } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { notifyProvidersChanged } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    executeProviderHeaderCta,
    findProxyEligibleFailedHost,
    signOutProviderHosts,
    signedInHostsForEntry
  } from '../model/providerHostActions';
  import type {
    UnifiedProviderEntry,
    UnifiedProviderHost,
    UnifiedProviderTone
  } from '../model/unifiedProviders';
  import ProviderPowerDrawer from './ProviderPowerDrawer.svelte';
  import type { ProviderUninstallRequest } from './ProviderUninstallModal.svelte';

  interface Props {
    entry: UnifiedProviderEntry;
    expanded?: boolean;
    onToggleExpand?: () => void;
    onEditCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost, focusKey: boolean) => void;
    onRemoveCustom?: (entry: UnifiedProviderEntry, host: UnifiedProviderHost) => void;
    onUninstall?: (request: ProviderUninstallRequest) => void;
  }

  let {
    entry,
    expanded = false,
    onToggleExpand,
    onEditCustom,
    onRemoveCustom,
    onUninstall
  }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let busy = $state(false);
  let busyKind = $state<'use' | 'cta' | 'signout' | 'cancel' | 'retry' | null>(null);
  let actionError = $state('');
  let statusNote = $state('');
  let copiedCommand = $state(false);
  let proxyFocusMachine = $state<string | null>(null);

  const signedInHosts = $derived(signedInHostsForEntry(entry));
  const proxyEligibleFailedHost = $derived(findProxyEligibleFailedHost(entry));

  function openProxyForMachine(machineName: string | null = null): void {
    const candidate =
      (machineName && entry.hosts.find((h) => h.machineName === machineName && !h.isLocal)) ??
      entry.hosts.find((h) => !h.isLocal && h.state === 'region_blocked') ??
      entry.hosts.find((h) => !h.isLocal && h.isInstalled) ??
      null;
    if (entry.supportsProxy && candidate) {
      proxyFocusMachine = candidate.machineName;
      if (!expanded) onToggleExpand?.();
      return;
    }
    if (!expanded) onToggleExpand?.();
  }

  const customBadgeLabel = $derived.by(() => {
    if (entry.isApiKey) return 'API key';
    if (!entry.isCustom) return null;
    return entry.acpVersion ? `Custom ACP v${entry.acpVersion}` : 'Custom ACP';
  });

  function toneDotClass(tone: UnifiedProviderTone): string {
    if (tone === 'good') return 'bg-emerald-400';
    if (tone === 'attention') return 'bg-amber-400';
    if (tone === 'bad') return 'bg-rose-400';
    return 'bg-[var(--color-text-3)]/50';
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
    statusNote = '';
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

  async function runCardAction(
    kind: 'use' | 'cta' | 'signout' | 'cancel' | 'retry',
    fn: (signal: AbortSignal) => Promise<void>
  ): Promise<void> {
    if (busy) return;
    const signal = scope.next();
    busy = true;
    busyKind = kind;
    actionError = '';
    statusNote = '';
    try {
      await fn(signal);
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        actionError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) {
        busy = false;
        busyKind = null;
      }
    }
  }

  async function handleUseProvider(): Promise<void> {
    await runCardAction('use', async (signal) => {
      await providerOpsStore.provision(
        { provider: entry.id, provisioned: true },
        { signal, autoOpenSignIn: true }
      );
    });
  }

  async function handleSignOutCard(): Promise<void> {
    if (signedInHosts.length === 0) return;
    await runCardAction('signout', async (signal) => {
      await signOutProviderHosts(
        entry.id,
        signedInHosts,
        {
          signOutProvider,
          detectNow: (m, p, o) => providerOpsStore.detectNow(m, p, o),
          notifyProvidersChanged
        },
        signal
      );
    });
  }

  async function handleHeaderCta(): Promise<void> {
    const cta = entry.headerCta;
    if (!cta || busy) return;
    if (cta.kind === 'set_api_key') {
      onEditCustom?.(entry, cta.host, true);
      return;
    }
    if (cta.kind === 'signin') {
      openSignIn(cta.host);
      return;
    }
    if (cta.kind === 'enable_proxy') {
      openProxyForMachine(cta.machineName);
      return;
    }
    await runCardAction('cta', async (signal) => {
      const outcome = await executeProviderHeaderCta(
        entry,
        {
          install: (a, o) => providerOpsStore.install(a, o),
          updateComponent: (a, o) => providerOpsStore.updateComponent(a, o),
          detectNow: (m, p, o) => providerOpsStore.detectNow(m, p, o),
          checkProvider: (a) => providerDirectoryStore.checkProvider(a)
        },
        signal
      );
      if (!signal.aborted && outcome.handled && outcome.statusNote) {
        statusNote = outcome.statusNote;
      }
    });
  }

  async function handleCancelAggregate(): Promise<void> {
    const agg = entry.aggregateOp;
    if (!agg || !agg.cancellable) return;
    await runCardAction('cancel', async (signal) => {
      for (const host of entry.hosts) {
        if (host.op?.cancellable) {
          await providerOpsStore.cancelOp(
            { opId: host.op.opId, machine: host.machineName },
            { signal }
          );
        }
      }
    });
  }

  async function handleRetryFailed(forceManagedCli = false): Promise<void> {
    const failedMachines = entry.hosts
      .filter((h) => h.op && (h.op.state === 'failed' || h.op.state === 'blocked'))
      .map((h) => h.machineName);
    await runCardAction('retry', async (signal) => {
      for (const machine of failedMachines) {
        if (signal.aborted) return;
        await providerOpsStore.install(
          forceManagedCli
            ? { machine, provider: entry.id, component: 'cli', forceRepair: true }
            : { machine, provider: entry.id },
          { signal }
        );
      }
    });
  }

  function handleDismissFailed(): void {
    for (const host of entry.hosts) {
      if (host.op && (host.op.state === 'failed' || host.op.state === 'blocked')) {
        providerOpsStore.dismissOp(host.machineName, entry.id);
      }
    }
  }

  async function handleCopyCommand(cmd: string): Promise<void> {
    actionError = '';
    try {
      await navigator.clipboard.writeText(cmd);
      copiedCommand = true;
    } catch (error) {
      copiedCommand = false;
      actionError = `Could not copy command to clipboard: ${presentError(error).summary}`;
    }
  }
</script>

<div
  class="border-border/70 bg-card/70 overflow-hidden rounded-xl border transition-colors {!entry.provisioned ||
  entry.enabled ||
  entry.installing
    ? ''
    : 'opacity-75'}"
  data-testid={`unified-provider-${entry.id}`}
>
  <div class="flex items-center justify-between gap-3 px-4 py-3.5">
    <button
      type="button"
      class="flex min-w-0 flex-1 items-center gap-3 text-left"
      aria-expanded={expanded}
      onclick={() => onToggleExpand?.()}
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
          {#if entry.hasDetectedHost && !entry.provisioned}
            <Chip tone="good" class="text-[10.5px]">Detected</Chip>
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
      {#if !entry.provisioned && !entry.installing}
        <Button
          variant={entry.hasDetectedHost ? 'default' : 'secondary'}
          size="sm"
          disabled={busy}
          onclick={() => void handleUseProvider()}
          data-testid={`use-provider-${entry.id}`}
        >
          {#if busyKind === 'use'}
            <WorkingSpinner size={12} />Starting…
          {:else}
            Use {entry.name}
          {/if}
        </Button>
      {:else if entry.installing && entry.aggregateOp && !entry.aggregateOp.error}
        {#if entry.aggregateOp.cancellable}
          <Button
            variant="ghost"
            size="sm"
            disabled={busy}
            onclick={() => void handleCancelAggregate()}
            data-testid={`cancel-provider-op-${entry.id}`}
          >
            Cancel
          </Button>
        {:else}
          <span class="text-[11.5px] text-[var(--color-text-3)]">Finalizing…</span>
        {/if}
      {:else if entry.provisioned}
        {#if entry.headerCta}
          {@const cta = entry.headerCta}
          {#if cta.kind === 'set_api_key'}
            <Button
              variant="default"
              size="sm"
              onclick={() => void handleHeaderCta()}
              data-testid={`set-api-key-cta-${entry.id}`}
            >
              <KeyRound class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'signin'}
            <Button
              variant={cta.primary ? 'default' : 'secondary'}
              size="sm"
              onclick={() => void handleHeaderCta()}
            >
              <LogIn class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'update_component'}
            <Button
              variant="default"
              size="sm"
              disabled={busy}
              onclick={() => void handleHeaderCta()}
              data-testid={`update-cli-cta-${entry.id}`}
            >
              <RefreshCw class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'repair' || cta.kind === 'reset_custom_path'}
            <Button
              variant={cta.kind === 'repair' && cta.tone === 'bad' ? 'destructive' : 'default'}
              size="sm"
              disabled={busy}
              onclick={() => void handleHeaderCta()}
            >
              <Wrench class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'enable_proxy'}
            <Button variant="secondary" size="sm" onclick={() => void handleHeaderCta()}>
              <Globe class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'region_help'}
            <Button
              variant="secondary"
              size="sm"
              disabled={busy}
              onclick={() => void handleHeaderCta()}
              data-testid={`region-recheck-cta-${entry.id}`}
            >
              <RefreshCw class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {:else if cta.kind === 'install_remote'}
            <Button
              variant="secondary"
              size="sm"
              disabled={busy}
              onclick={() => void handleHeaderCta()}
            >
              <Download class="size-3.5" aria-hidden="true" />
              {cta.label}
            </Button>
          {/if}
        {:else if entry.enabled && signedInHosts.length > 0}
          <Button
            variant="ghost"
            size="sm"
            disabled={busy}
            onclick={() => void handleSignOutCard()}
            data-testid={`sign-out-provider-${entry.id}`}
          >
            {#if busyKind === 'signout'}
              <WorkingSpinner size={12} />Signing out…
            {:else}
              <LogOut class="size-3.5" aria-hidden="true" />
              Sign out
            {/if}
          </Button>
        {/if}

        <Switch
          checked={entry.enabled}
          aria-label={`Enable ${entry.name}`}
          onCheckedChange={(checked) => void handleToggle(checked)}
        />
      {/if}

      <button
        type="button"
        class="text-muted-foreground hover:bg-accent/60 hover:text-foreground inline-flex size-7 items-center justify-center rounded-lg transition-colors"
        aria-label={expanded ? `Hide ${entry.name} details` : `Configure ${entry.name}`}
        aria-expanded={expanded}
        title={expanded ? 'Hide details' : 'Models, machines & advanced paths'}
        onclick={() => onToggleExpand?.()}
      >
        {#if expanded}
          <ChevronDown class="size-4" aria-hidden="true" />
        {:else}
          <ChevronRight class="size-4" aria-hidden="true" />
        {/if}
      </button>
    </div>
  </div>

  {#if entry.aggregateOp}
    {@const agg = entry.aggregateOp}
    {@const singleHostErrorShownInDrawer =
      expanded &&
      agg.error &&
      entry.hosts.length === 1 &&
      Boolean(entry.hosts[0].op && (entry.hosts[0].op.state === 'failed' || entry.hosts[0].op.state === 'blocked'))}
    {#if agg.error && !singleHostErrorShownInDrawer}
      <div class="border-border/60 flex flex-col gap-2 border-t bg-rose-500/10 px-4 py-2.5 text-[12px]">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="text-rose-200">{agg.errorDetail || agg.stepText}</span>
          <div class="flex items-center gap-1.5">
            {#if proxyEligibleFailedHost}
              <Button
                variant="secondary"
                size="xs"
                onclick={() => openProxyForMachine(proxyEligibleFailedHost.machineName)}
              >
                Enable US Proxy &amp; Retry
              </Button>
            {/if}
            {#if agg.recoveryAction === 'external_managed'}
              <Button variant="secondary" size="xs" disabled={busy} onclick={() => void handleRetryFailed(true)}>
                Install managed CLI
              </Button>
            {:else}
              <Button variant="secondary" size="xs" disabled={busy} onclick={() => void handleRetryFailed()}>
                Retry
              </Button>
            {/if}
            <Button variant="ghost" size="xs" onclick={handleDismissFailed}>
              Dismiss
            </Button>
          </div>
        </div>
        {#if agg.prereqCommand}
          <div class="flex items-center justify-between gap-2 rounded-md border border-white/10 bg-black/30 px-2.5 py-1.5">
            <code class="truncate font-mono text-[11.5px] text-[var(--color-text)]">{agg.prereqCommand}</code>
            <Button variant="ghost" size="xs" onclick={() => void handleCopyCommand(agg.prereqCommand!)}>
              <Copy class="size-3" aria-hidden="true" />
              {copiedCommand ? 'Copied' : 'Copy command'}
            </Button>
          </div>
        {/if}
      </div>
    {:else if !agg.error}
      <div class="border-border/60 flex flex-col gap-1 border-t bg-white/[0.02] px-4 py-2.5">
        <div class="flex items-center justify-between gap-2 text-[11.5px] text-[var(--color-text-2)]">
          <span class="truncate">
            {#if agg.stepCount > 0}Step {agg.stepIndex} of {agg.stepCount} · {/if}{agg.stepText}
          </span>
          {#if agg.percent !== null}
            <span class="font-mono tabular-nums">{Math.round(agg.percent)}%</span>
          {/if}
        </div>
        <div class="h-1.5 w-full overflow-hidden rounded-full bg-white/10">
          {#if agg.percent !== null}
            <div
              class="bg-[var(--color-accent)] h-full rounded-full transition-[width] duration-150"
              style:width={`${Math.max(0, Math.min(100, agg.percent))}%`}
            ></div>
          {:else}
            <div class="provider-step-indeterminate bg-[var(--color-accent)] h-full rounded-full"></div>
          {/if}
        </div>
      </div>
    {/if}
  {/if}

  {#if statusNote}
    <p class="px-4 pb-2.5 text-[12px] text-[var(--color-text-2)]">{statusNote}</p>
  {/if}
  {#if actionError}
    <p class="text-destructive px-4 pb-2.5 text-[12px]">{actionError}</p>
  {/if}

  {#if expanded}
    <ProviderPowerDrawer
      {entry}
      focusMachine={proxyFocusMachine}
      {onEditCustom}
      {onRemoveCustom}
      {onUninstall}
    />
  {/if}
</div>

<style>
  @keyframes providerStepSweep {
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

  .provider-step-indeterminate {
    animation: providerStepSweep 1.25s ease-in-out infinite;
  }
</style>

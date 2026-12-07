<!--
  CapsuleProviderRow.svelte — Compact provider row inside the Orb 2 Agents & Machines popover.
  Shows Use / progress bar / inline error with Retry & Dismiss / Repair / Sign in / status dot.
-->
<script lang="ts">
  import LogIn from '@lucide/svelte/icons/log-in';
  import X from '@lucide/svelte/icons/x';
  import {
    findProxyEligibleFailedHost,
    type UnifiedProviderEntry,
    type UnifiedProviderHost
  } from '@/pages/settings';
  import { Button } from '@/shared/ui/button';
  import { ProviderIcon } from '@/shared/ui/provider-icon';

  interface Props {
    entry: UnifiedProviderEntry;
    busy: boolean;
    onQuickUse: (entry: UnifiedProviderEntry) => void;
    onQuickRepair: (entry: UnifiedProviderEntry) => void;
    onCancelInstall: (entry: UnifiedProviderEntry) => void;
    onRetryError: (entry: UnifiedProviderEntry) => void;
    onDismissError: (entry: UnifiedProviderEntry) => void;
    onOpenSignIn: (entry: UnifiedProviderEntry, host: UnifiedProviderHost) => void;
    onOpenSettings: () => void;
  }

  let {
    entry,
    busy,
    onQuickUse,
    onQuickRepair,
    onCancelInstall,
    onRetryError,
    onDismissError,
    onOpenSignIn,
    onOpenSettings
  }: Props = $props();

  const signInHost = $derived(entry.needsSignInHost ?? entry.defaultSignInHost);
  const proxyFailedHost = $derived(findProxyEligibleFailedHost(entry));
  const needsAuth = $derived(
    entry.provisioned &&
      entry.enabled &&
      !entry.brokenAction &&
      entry.supportsSignIn &&
      (Boolean(entry.needsSignInHost) || entry.hosts.every((h) => h.state !== 'signed_in'))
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
</script>

<div class="bg-secondary/35 flex flex-col gap-1.5 rounded-lg px-2.5 py-2">
  <div class="flex items-center justify-between gap-2">
    <div class="flex min-w-0 flex-1 items-center gap-2">
      <span class="shrink-0">
        <ProviderIcon icon={entry.icon} size={15} />
      </span>
      <div class="flex min-w-0 flex-1 flex-col">
        <span class="truncate text-[13px] font-medium text-[var(--color-text)]">{entry.name}</span>
        <span
          class="line-clamp-2 break-words text-[11.5px] leading-[1.35] text-[var(--color-text-2)]"
          title={entry.summaryText}
        >
          {entry.summaryText}
        </span>
      </div>
    </div>

    {#if entry.installing && entry.aggregateOp && !entry.aggregateOp.error}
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
            onclick={() => onCancelInstall(entry)}
          >
            <X class="size-3.5" aria-hidden="true" />
          </button>
        {/if}
      </div>
    {:else if !entry.provisioned}
      <Button
        variant={entry.hasDetectedHost ? 'default' : 'secondary'}
        size="xs"
        disabled={busy}
        onclick={() => onQuickUse(entry)}
      >
        Use
      </Button>
    {:else if entry.brokenAction && entry.headerCta}
      {@const cta = entry.headerCta}
      <Button
        variant={cta.kind === 'update_component'
          ? 'default'
          : cta.kind === 'reset_custom_path' || cta.kind === 'enable_proxy' || cta.kind === 'region_help'
            ? 'secondary'
            : 'destructive'}
        size="xs"
        disabled={busy}
        onclick={() => onQuickRepair(entry)}
      >
        {cta.kind === 'update_component'
          ? 'Update'
          : cta.kind === 'enable_proxy'
            ? 'US Proxy'
            : cta.kind === 'region_help'
              ? 'Re-check'
              : 'Repair'}
      </Button>
    {:else if needsAuth && signInHost?.engineMachine && signInHost.entityId}
      <Button
        variant={entry.needsSignInHost ? 'default' : 'secondary'}
        size="xs"
        onclick={() => onOpenSignIn(entry, signInHost)}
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

  {#if entry.aggregateOp?.error}
    <div
      class="flex flex-col gap-1.5 rounded-md border border-rose-500/30 bg-rose-500/12 px-2 py-1.5 text-[11.5px]"
      data-testid={`capsule-provider-error-${entry.id}`}
    >
      <span class="break-words text-rose-200">
        {entry.aggregateOp.errorDetail || entry.aggregateOp.stepText}
      </span>
      <div class="flex flex-wrap items-center justify-end gap-1.5">
        {#if proxyFailedHost}
          <Button variant="secondary" size="xs" onclick={onOpenSettings}>
            US Proxy
          </Button>
        {/if}
        <Button variant="secondary" size="xs" disabled={busy} onclick={() => onRetryError(entry)}>
          Retry
        </Button>
        <Button variant="ghost" size="xs" onclick={() => onDismissError(entry)}>
          Dismiss
        </Button>
      </div>
    </div>
  {:else if entry.installing && entry.aggregateOp}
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

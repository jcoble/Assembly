<!--
  DetectedProvidersBanner.svelte — Non-modal emerald confirmation banner in Settings → Providers
  for pre-existing local CLIs, plus sequential batch sign-in summary after batch confirmation.
  Nothing downloads until the user explicitly confirms.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import LogIn from '@lucide/svelte/icons/log-in';
  import { providerOpsStore } from '@/entities/provider';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { evaluateDetectAdoptSettlement } from '../model/detectedBannerSettlement';
  import { isDetectionCliOutdated } from '../model/unifiedProviderHelpers';
  import type { UnifiedProviderEntry } from '../model/unifiedProviders';

  interface Props {
    providers: readonly UnifiedProviderEntry[];
  }

  let { providers }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let selectedMap = $state<Record<string, boolean>>({});
  let updateOutdated = $state(true);
  let submitting = $state(false);
  let submitError = $state('');
  let batchSubmittedIds = $state<string[]>([]);
  let pendingAdopt = $state<{ providerIds: string[]; opIds: string[] } | null>(null);

  const detectedEntries = $derived(
    providers.filter((entry) => !entry.provisioned && !entry.installing && entry.hasDetectedHost)
  );

  // Pre-check newly detected providers by default without overwriting user unchecks.
  $effect(() => {
    const next = { ...selectedMap };
    let changed = false;
    for (const entry of detectedEntries) {
      if (!(entry.id in next)) {
        next[entry.id] = true;
        changed = true;
      }
    }
    if (changed) selectedMap = next;
  });

  // Derive sequential batch sign-in summary once a batch `Use selected (N)` settles.
  $effect(() => {
    if (batchSubmittedIds.length === 0) return;
    const tracked = providers.filter((p) => batchSubmittedIds.includes(p.id));
    if (tracked.length === 0 || tracked.some((p) => p.installing)) return;
    const readyNames = tracked
      .filter((p) => p.hosts.some((h) => h.state === 'signed_in'))
      .map((p) => p.name);
    const remainingIds = tracked
      .filter((p) => p.needsSignInHost && !p.brokenAction)
      .map((p) => p.id);
    untrack(() => {
      if (remainingIds.length > 0) {
        providerOpsStore.setBatchSignInSummary({
          totalSelected: tracked.length,
          readyNames,
          remainingProviderIds: remainingIds
        });
      }
      batchSubmittedIds = [];
    });
  });

  // Settle adoption before dismissing the banner so failed/cancelled ops stay visible with errors.
  $effect(() => {
    const active = pendingAdopt;
    if (!active) return;
    const settlement = evaluateDetectAdoptSettlement({
      pendingProviderIds: active.providerIds,
      pendingOpIds: active.opIds,
      providers,
      opsById: providerOpsStore.opsById
    });
    if (settlement.status === 'succeeded') {
      untrack(() => {
        pendingAdopt = null;
        providerOpsStore.dismissDetectBanner();
      });
    } else if (settlement.status === 'failed') {
      untrack(() => {
        pendingAdopt = null;
        submitError = settlement.errorMessage;
      });
    }
  });

  const selectedIds = $derived(
    detectedEntries.filter((entry) => selectedMap[entry.id] !== false).map((entry) => entry.id)
  );

  const detectedNamesText = $derived.by(() => {
    const names = detectedEntries.map((e) => e.name);
    if (names.length === 0) return '';
    if (names.length === 1) return names[0];
    if (names.length === 2) return `${names[0]} and ${names[1]}`;
    return `${names.slice(0, -1).join(', ')}, and ${names[names.length - 1]}`;
  });

  const batchSummary = $derived(providerOpsStore.batchSignInSummary);
  const nextBatchSignInEntry = $derived.by(() => {
    if (!batchSummary) return null;
    for (const id of batchSummary.remainingProviderIds) {
      const entry = providers.find((p) => p.id === id);
      if (entry?.needsSignInHost) return entry;
    }
    return null;
  });

  async function handleConfirmSelected(): Promise<void> {
    if (submitting || selectedIds.length === 0) return;
    const signal = scope.next();
    submitting = true;
    submitError = '';
    pendingAdopt = null;
    const chosen = [...selectedIds];
    const startedOpIds: string[] = [];
    try {
      if (chosen.length > 1) {
        batchSubmittedIds = chosen;
      }
      for (const providerId of chosen) {
        if (signal.aborted) return;
        const reply = await providerOpsStore.provision(
          { provider: providerId, provisioned: true, updateOutdated },
          { signal, autoOpenSignIn: chosen.length === 1 }
        );
        for (const op of reply.operations ?? []) {
          if (op?.opId) startedOpIds.push(op.opId);
        }
      }
      if (!signal.aborted) {
        const immediate = evaluateDetectAdoptSettlement({
          pendingProviderIds: chosen,
          pendingOpIds: startedOpIds,
          providers,
          opsById: providerOpsStore.opsById
        });
        if (immediate.status === 'succeeded') {
          providerOpsStore.dismissDetectBanner();
        } else if (immediate.status === 'failed') {
          submitError = immediate.errorMessage;
        } else if (immediate.status === 'pending') {
          pendingAdopt = { providerIds: chosen, opIds: startedOpIds };
        }
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        pendingAdopt = null;
        submitError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) submitting = false;
    }
  }

  function openBatchSignIn(entry: UnifiedProviderEntry): void {
    const host = entry.needsSignInHost ?? entry.defaultSignInHost;
    if (!host?.engineMachine || !host.entityId) return;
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
</script>

{#if detectedEntries.length > 0 && !providerOpsStore.detectBannerDismissed}
  <div
    class="flex flex-col gap-3 rounded-xl border border-emerald-500/35 bg-gradient-to-b from-emerald-500/12 to-emerald-500/5 p-4"
    data-testid="detected-providers-banner"
  >
    <div class="flex flex-col gap-1">
      <h4 class="text-[13.5px] font-bold text-[var(--color-text)]">
        We detected {detectedNamesText} on {providerOpsStore.localMachineLabel} — would you like to use {detectedEntries.length === 1 ? 'it' : 'them'} in Assembly?
      </h4>
      <p class="text-[12px] text-[var(--color-text-2)]">
        Nothing downloads until you confirm. Choose which detected tools to connect now.
      </p>
    </div>

    <div class="flex flex-col gap-2">
      {#each detectedEntries as entry (entry.id)}
        {@const localHost = entry.hosts.find((h) => h.isLocal) ?? entry.hosts[0]}
        {@const det = localHost?.detection}
        {@const outdated = isDetectionCliOutdated(det)}
        <label
          class="flex cursor-pointer items-center justify-between gap-3 rounded-lg border border-white/10 bg-black/25 px-3 py-2"
        >
          <div class="flex min-w-0 items-center gap-2.5">
            <input
              type="checkbox"
              class="accent-[var(--color-accent)] size-3.5 shrink-0"
              checked={selectedMap[entry.id] !== false}
              disabled={submitting}
              onchange={(e) => {
                selectedMap = { ...selectedMap, [entry.id]: e.currentTarget.checked };
              }}
            />
            <ProviderIcon icon={entry.icon} size={16} />
            <div class="flex min-w-0 flex-col">
              <span class="text-[12.5px] font-semibold text-[var(--color-text)]">
                {entry.name}
                {#if det?.cliVersion}
                  <span class="ml-1 font-mono text-[11.5px] font-normal text-[var(--color-text-3)]">
                    v{det.cliVersion}{outdated ? ` → ${det.latestVersion}` : ''}
                  </span>
                {/if}
              </span>
              <span class="truncate text-[11.5px] text-[var(--color-text-2)]">
                {#if outdated}
                  Update available {det?.cliVersion} → {det?.latestVersion} · Ready to connect
                {:else if det?.estimatedDownloadMb && det.estimatedDownloadMb > 0}
                  Ready to connect · ~{Math.round(det.estimatedDownloadMb)} MB download
                {:else}
                  Ready to connect
                {/if}
              </span>
            </div>
          </div>

          <Chip tone={outdated ? 'attention' : 'good'} class="shrink-0 text-[11px]">
            {outdated ? 'Update available' : `Found on ${providerOpsStore.localMachineLabel}`}
          </Chip>
        </label>
      {/each}
    </div>

    {#if submitError}
      <p class="text-[12px] text-rose-400">{submitError}</p>
    {/if}

    <div class="flex flex-wrap items-center justify-between gap-3 pt-0.5">
      <label class="flex cursor-pointer items-center gap-2 text-[12px] text-[var(--color-text-2)]">
        <input
          type="checkbox"
          class="accent-[var(--color-accent)] size-3.5 shrink-0"
          bind:checked={updateOutdated}
          disabled={submitting}
        />
        <span>Update outdated tools during setup</span>
      </label>

      <div class="flex items-center gap-2">
        <Button
          variant="ghost"
          size="sm"
          disabled={submitting}
          onclick={() => providerOpsStore.dismissDetectBanner()}
        >
          Not now
        </Button>
        <Button
          variant="default"
          size="sm"
          disabled={submitting || selectedIds.length === 0}
          onclick={() => void handleConfirmSelected()}
          data-testid="use-selected-detected-btn"
        >
          Use selected ({selectedIds.length})
        </Button>
      </div>
    </div>
  </div>
{:else if submitError && !providerOpsStore.detectBannerDismissed}
  <div
    class="flex items-center justify-between gap-3 rounded-xl border border-rose-500/35 bg-rose-500/10 px-4 py-2.5 text-[12px]"
    role="alert"
    data-testid="detected-providers-error"
  >
    <span class="text-rose-200">{submitError}</span>
    <Button variant="ghost" size="xs" onclick={() => (submitError = '')}>Dismiss</Button>
  </div>
{/if}

{#if batchSummary && nextBatchSignInEntry}
  <div
    class="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-amber-400/35 bg-amber-500/10 px-4 py-3"
    data-testid="batch-signin-summary-banner"
  >
    <div class="flex min-w-0 flex-col gap-0.5">
      <span class="text-[13px] font-bold text-[var(--color-text)]">
        Setup complete · {batchSummary.readyNames.length} of {batchSummary.totalSelected} ready
      </span>
      <span class="text-[12px] text-[var(--color-text-2)]">
        {#if batchSummary.readyNames.length > 0}
          {batchSummary.readyNames.join(', ')} ready.{' '}
        {/if}
        Sign in to {nextBatchSignInEntry.name} to finish.
      </span>
    </div>
    <div class="flex items-center gap-2">
      <Button variant="default" size="sm" onclick={() => openBatchSignIn(nextBatchSignInEntry)}>
        <LogIn class="size-3.5" aria-hidden="true" />
        Sign in to {nextBatchSignInEntry.name}
      </Button>
      <Button variant="ghost" size="sm" onclick={() => providerOpsStore.setBatchSignInSummary(null)}>
        Dismiss
      </Button>
    </div>
  </div>
{/if}

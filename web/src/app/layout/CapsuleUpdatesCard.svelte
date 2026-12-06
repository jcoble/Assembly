<!--
  CapsuleUpdatesCard.svelte — Independent Track 2 (App + Remote Backend background download,
  one-button apply, inline Active-Agent Safety Guard) & Track 1 (compact 1-line tool auto-update
  strip) rendered inside the 368px Orb 2 popover. Track 1 never hides Track 2.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ArrowDownToLine from '@lucide/svelte/icons/arrow-down-to-line';
  import Clock from '@lucide/svelte/icons/clock';
  import ShieldAlert from '@lucide/svelte/icons/shield-alert';
  import Terminal from '@lucide/svelte/icons/terminal';
  import X from '@lucide/svelte/icons/x';
  import {
    applyUpdatesAll,
    cancelMachineUpdates,
    cancelUpdatesApplyWait,
    installMachineUpdate,
    isSocketAbort,
    previewUpdatesApply,
    startMachineUpdates,
    type ApplyPreviewReplyDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { formatBytesMb, type Track1ToolsSummary, type Track2UpdateSummary } from './capsuleModel';

  interface Props {
    track2: Track2UpdateSummary;
    track1: Track1ToolsSummary;
    busyKey: string | null;
    onBusyChange: (next: string | null) => void;
    onMessage: (status: string, error: string) => void;
  }

  let { track2, track1, busyKey, onBusyChange, onMessage }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let safetyPreview = $state<ApplyPreviewReplyDto | null>(null);

  const bytesLabel = $derived(formatBytesMb(track2.bytesDownloaded, track2.bytesTotal));
  const isPtyOnly = $derived(
    Boolean(
      safetyPreview &&
        safetyPreview.activeAgentSessions.length === 0 &&
        safetyPreview.openTerminals.length > 0
    )
  );

  async function handlePrimaryTrack2Click(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    onBusyChange('track2');
    onMessage('', '');
    try {
      if (!track2.ready && track2.needsDownload) {
        if (track2.desktopTargets) {
          await startMachineUpdates({ signal });
        }
        for (const remote of track2.remoteTargetNames) {
          if (signal.aborted) return;
          await installMachineUpdate(remote, { signal });
        }
        return;
      }

      const preview = await previewUpdatesApply({}, { signal });
      if (signal.aborted) return;
      if (preview.canApplyImmediately) {
        await applyUpdatesAll({ mode: 'now_if_idle' }, { signal });
        if (!signal.aborted) {
          onMessage(
            track2.desktopTargets ? 'Restarting Assembly…' : 'Updating connected remotes…',
            ''
          );
        }
      } else {
        safetyPreview = preview;
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        onMessage('', presentError(error).summary);
      }
    } finally {
      if (busyKey === 'track2') onBusyChange(null);
    }
  }

  async function handleApplyMode(
    mode: 'now_if_idle' | 'wait_idle' | 'idle_only',
    allowCloseTerminals = false
  ): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    onBusyChange(`apply:${mode}`);
    onMessage('', '');
    try {
      await applyUpdatesAll({ mode, allowCloseTerminals }, { signal });
      if (!signal.aborted) {
        safetyPreview = null;
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        onMessage('', presentError(error).summary);
      }
    } finally {
      if (busyKey === `apply:${mode}`) onBusyChange(null);
    }
  }

  async function handleCancelDownload(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    onBusyChange('cancel-download');
    try {
      await cancelMachineUpdates({ signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        onMessage('', presentError(error).summary);
      }
    } finally {
      if (busyKey === 'cancel-download') onBusyChange(null);
    }
  }

  async function handleCancelWait(): Promise<void> {
    if (busyKey !== null) return;
    const signal = scope.next();
    onBusyChange('cancel-wait');
    try {
      await cancelUpdatesApplyWait({}, { signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        onMessage('', presentError(error).summary);
      }
    } finally {
      if (busyKey === 'cancel-wait') onBusyChange(null);
    }
  }
</script>

{#if track2.downloading}
  <div
    class="border-border/60 flex flex-col gap-2 border-b bg-white/[0.04] px-3.5 py-3"
    data-testid="capsule-track2-downloading"
  >
    <div class="flex items-center justify-between gap-2">
      <span class="text-[12.5px] font-semibold text-[var(--color-text)]">
        Downloading {track2.targetVersion ? `Assembly ${track2.targetVersion}` : 'update'}{track2.percent !== null ? ` · ${track2.percent}%` : '…'}
      </span>
      {#if track2.cancellable}
        <Button
          variant="ghost"
          size="xs"
          disabled={busyKey !== null}
          onclick={() => void handleCancelDownload()}
        >
          <X class="size-3" aria-hidden="true" />Cancel
        </Button>
      {/if}
    </div>
    <div class="bg-border/60 h-1.5 w-full overflow-hidden rounded-full">
      <div
        class="h-full rounded-full bg-[var(--color-accent)] transition-[width] duration-150"
        style:width={`${track2.percent ?? 15}%`}
      ></div>
    </div>
    {#if track2.machineBreakdown || bytesLabel}
      <div class="flex items-center justify-between gap-2 text-[11px] text-[var(--color-text-3)]">
        <span class="truncate">{track2.machineBreakdown ?? track2.note ?? ''}</span>
        {#if bytesLabel}
          <span class="shrink-0 font-mono">{bytesLabel}</span>
        {/if}
      </div>
    {/if}
  </div>
{:else if track2.waitingIdle}
  <div
    class="border-border/60 flex items-center justify-between gap-2.5 border-b bg-[var(--color-attention-bg)] px-3.5 py-3"
    data-testid="capsule-track2-waiting"
  >
    <div class="flex min-w-0 flex-col gap-0.5">
      <span class="flex items-center gap-1.5 text-[12.5px] font-bold text-[var(--color-attention)]">
        <Clock class="size-3.5 shrink-0" aria-hidden="true" />
        Waiting for {track2.waitingCount} active {track2.waitingCount === 1 ? 'session' : 'sessions'}…
      </span>
      <span class="text-[11.5px] text-[var(--color-text-2)]">
        Will update {track2.targetLabels.join(' & ') || 'targets'} automatically once idle.
      </span>
    </div>
    <Button
      variant="ghost"
      size="xs"
      disabled={busyKey !== null}
      onclick={() => void handleCancelWait()}
    >
      Cancel wait
    </Button>
  </div>
{:else if safetyPreview}
  <div
    class="border-border/60 flex flex-col gap-2 border-b bg-amber-500/10 px-3.5 py-2.5"
    data-testid="capsule-track2-safety-guard"
  >
    <div class="flex items-center justify-between gap-2">
      <Chip tone="good" class="text-[10.5px]">
        Assembly {safetyPreview.targetVersion ?? track2.targetVersion ?? ''} ready
      </Chip>
      <span class="truncate text-[11.5px] text-[var(--color-text-2)]">
        {track2.targetLabels.join(' · ')}
      </span>
    </div>
    <div class="flex items-center gap-2 text-[var(--color-attention)]">
      <ShieldAlert class="size-4 shrink-0" aria-hidden="true" />
      <span class="text-[12.5px] font-bold text-[var(--color-text)]">
        {#if isPtyOnly}
          {safetyPreview.openTerminals.length} open {safetyPreview.openTerminals.length === 1 ? 'terminal' : 'terminals'}
        {:else}
          {safetyPreview.activeAgentSessions.length} active agent {safetyPreview.activeAgentSessions.length === 1 ? 'session' : 'sessions'} running
        {/if}
      </span>
    </div>
    <div class="flex flex-col gap-1 rounded-lg border border-amber-400/25 bg-black/30 px-2.5 py-1.5 text-[11.5px]">
      {#if isPtyOnly}
        <span class="text-[var(--color-text-2)]">0 active agent sessions — restart will close your open shell:</span>
      {:else}
        {#each safetyPreview.activeAgentSessions as session (session.sessionId)}
          <div class="flex items-center justify-between gap-2">
            <span class="truncate font-semibold text-[var(--color-text)]">• {session.title}</span>
            <span class="shrink-0 text-[var(--color-text-3)]">
              {session.machine}{session.provider ? ` · ${session.provider}` : ''}
            </span>
          </div>
        {/each}
      {/if}
      {#if safetyPreview.openTerminals.length > 0}
        <div
          class="flex items-center justify-between gap-2 text-[var(--color-attention)] {!isPtyOnly
            ? 'mt-0.5 border-t border-white/10 pt-1'
            : ''}"
        >
          <span class="flex items-center gap-1">
            <Terminal class="size-3 shrink-0" aria-hidden="true" />
            {safetyPreview.openTerminals.length} open {safetyPreview.openTerminals.length === 1 ? 'terminal' : 'terminals'} on {safetyPreview.openTerminals[0].machine}
          </span>
          <span>closes on restart</span>
        </div>
      {/if}
    </div>
    <div class="flex flex-wrap items-center gap-1.5">
      {#if isPtyOnly}
        <Button
          variant="secondary"
          size="xs"
          class="border-amber-400/40 bg-amber-500/20 text-amber-200 hover:bg-amber-500/30"
          disabled={busyKey !== null}
          onclick={() => void handleApplyMode('now_if_idle', true)}
        >
          Close terminals &amp; update
        </Button>
      {:else}
        <Button
          variant="secondary"
          size="xs"
          class="border-amber-400/40 bg-amber-500/20 text-amber-200 hover:bg-amber-500/30"
          disabled={busyKey !== null}
          onclick={() => void handleApplyMode('wait_idle')}
        >
          {safetyPreview.idleStagedMachines.length > 0 ? 'Wait until idle' : 'Wait until idle & update'}
        </Button>
        {#if safetyPreview.idleStagedMachines.length > 0}
          <Button
            variant="secondary"
            size="xs"
            disabled={busyKey !== null}
            onclick={() => void handleApplyMode('idle_only')}
          >
            {safetyPreview.idleStagedMachines.length === 1
              ? `Update ${safetyPreview.idleStagedMachines[0]} now`
              : 'Update idle machines'}
          </Button>
        {/if}
      {/if}
      <Button variant="ghost" size="xs" onclick={() => (safetyPreview = null)}>Cancel</Button>
    </div>
  </div>
{:else if track2.actionable}
  <div
    class="border-border/60 bg-emerald-500/12 flex flex-col gap-1.5 border-b px-3.5 py-3"
    data-testid="capsule-track2-ready"
  >
    <div class="flex items-center justify-between gap-2.5">
      <div class="flex min-w-0 flex-col gap-0.5">
        <span class="text-[13px] font-semibold text-[var(--color-text)]">
          {track2.ready
            ? `Assembly ${track2.targetVersion ?? ''} ready`
            : `Assembly ${track2.targetVersion ?? ''} available`}
        </span>
        <span class="truncate text-[11.5px] text-[var(--color-text-2)]">
          {track2.targetLabels.join(' · ')}
        </span>
      </div>
      <Button
        variant="default"
        size="xs"
        disabled={busyKey !== null}
        onclick={() => void handlePrimaryTrack2Click()}
      >
        <ArrowDownToLine class="size-3" aria-hidden="true" />
        {track2.primaryButtonLabel}
      </Button>
    </div>
    {#each track2.failedMachines as failure (failure.machine)}
      <p class="text-[11px] text-amber-300">{failure.machine} failed: {failure.reason}</p>
    {/each}
  </div>
{/if}

{#if track1.active}
  <div
    class="border-border/60 flex items-center justify-between gap-2 border-b bg-white/[0.02] px-3.5 py-1.5 text-[11.5px]"
    data-testid="capsule-track1-strip"
  >
    <span class="truncate text-[var(--color-text-2)]">
      Tools: {track1.summaryText}
    </span>
    <span class="shrink-0 text-[var(--color-text-3)]">No restart needed</span>
  </div>
{/if}

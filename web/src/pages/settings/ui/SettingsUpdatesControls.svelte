<!--
  SettingsUpdatesControls.svelte — TSK-1757 two-track Updates controls under Settings → General:
  Track 1 ("Automatic tool updates" toggle), Track 2 ("Background app updates" toggle), and the
  unified Machines update deck with preflight safety guard (`updates/applyPreview` + `applyAll`).
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Laptop from '@lucide/svelte/icons/laptop';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Server from '@lucide/svelte/icons/server';
  import { isMachineConnected, machineDirectoryStore, type MachineSummary } from '@/entities/machine';
  import { providerOpsStore } from '@/entities/provider';
  import {
    applyUpdatesAll,
    cancelMachineUpdates,
    cancelUpdatesApplyWait,
    checkLocalDesktopUpdate,
    checkMachineUpdates,
    connectMachine,
    isSocketAbort,
    previewUpdatesApply,
    startMachineUpdates,
    type ApplyPreviewReplyDto
  } from '@/shared/api';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import UpdateSafetyGuardDialog from './UpdateSafetyGuardDialog.svelte';

  interface Props {
    rowId: 'updates-auto-tools' | 'updates-background-app' | 'updates-machines';
  }

  let { rowId }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let checkingAll = $state(false);
  let busyKey = $state<string | null>(null);
  let statusNote = $state('');
  let errorNote = $state('');
  let safetyPreview = $state<{ machine: string | undefined; data: ApplyPreviewReplyDto } | null>(null);
  let safetyBusy = $state(false);
  let safetyError = $state('');

  const autoToolsEnabled = $derived(
    preferencesStore.get<boolean>(PREFERENCE_KEYS.autoUpdateTools) !== false
  );
  const autoDownloadEnabled = $derived(
    preferencesStore.get<boolean>(PREFERENCE_KEYS.autoDownloadUpdates) !== false
  );

  const localMachine = $derived(
    machineDirectoryStore.getByName('local') ??
      machineDirectoryStore.list.find((m) => m.local || m.kind === 'local' || !m.name) ??
      null
  );

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter((m) => !m.local && m.kind !== 'local' && Boolean(m.name))
  );

  const machineRows = $derived.by(() => {
    const out: { machine: MachineSummary | null; name: string; label: string; isLocal: boolean }[] = [
      {
        machine: localMachine,
        name: 'local',
        label: providerOpsStore.localMachineLabel,
        isLocal: true
      }
    ];
    for (const remote of remoteMachines) {
      out.push({
        machine: remote,
        name: remote.name,
        label: remote.name,
        isLocal: false
      });
    }
    return out;
  });

  function isMachineStaged(machine: MachineSummary | null): boolean {
    if (!machine) return false;
    if (machine.restartReady) return true;
    return (machine.updates ?? []).some(
      (item) => (item.kind === 'desktop' || item.kind === 'backend') && item.stageState === 'staged'
    );
  }

  const readyMachineCount = $derived(
    machineRows.filter((row) => isMachineStaged(row.machine)).length
  );

  function appItemFor(machine: MachineSummary | null, isLocal: boolean) {
    const items = machine?.updates ?? [];
    if (isLocal) {
      return items.find((item) => item.kind === 'desktop') ?? null;
    }
    return items.find((item) => item.kind === 'backend' || item.kind === 'desktop') ?? null;
  }

  function isMachineBehind(machine: MachineSummary | null, isLocal: boolean): boolean {
    if (!machine) return false;
    const item = appItemFor(machine, isLocal);
    if (item?.state === 'behind') return true;
    if (!isLocal && machine.backend?.differs) return true;
    return false;
  }

  function formatDownloadMb(bytes: number | null | undefined): string | null {
    if (typeof bytes !== 'number' || !Number.isFinite(bytes) || bytes <= 0) return null;
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  }

  function describeMachineTrack2(machine: MachineSummary | null, isLocal: boolean): string {
    if (!machine) return isLocal ? 'Checking current release status…' : 'Offline';
    if (!isLocal && !isMachineConnected(machine)) return 'Offline · connect to check updates';
    if (machine.applyWaitingIdle) {
      const n = machine.applyWaitingCount ?? machine.localActiveRuns ?? 1;
      return `Waiting for ${n} active ${n === 1 ? 'session' : 'sessions'} to finish before restarting…`;
    }
    if (machine.restarting) return machine.restartNote || 'Restarting and reconnecting…';
    if (machine.updating) {
      const pct = typeof machine.updatePercent === 'number' ? ` (${Math.round(machine.updatePercent)}%)` : '';
      const dl = formatDownloadMb(machine.bytesDownloaded);
      const tot = formatDownloadMb(machine.bytesTotal);
      const bytesStr = dl && tot ? ` · ${dl} / ${tot}` : '';
      return `${machine.updateNote || 'Downloading update'}${pct}${bytesStr}`;
    }
    const item = appItemFor(machine, isLocal);
    const stagedVer = machine.restartReady || item?.stagedVersion || item?.wanted;
    if (isMachineStaged(machine)) {
      return stagedVer
        ? `Assembly ${stagedVer} staged and ready`
        : 'Update staged and ready';
    }
    if (isMachineBehind(machine, isLocal)) {
      const wanted = item?.wanted || machine.backend?.localVersion;
      return wanted ? `Assembly ${wanted} available` : 'Update available';
    }
    if (item?.state === 'current' && item.current) {
      return `Assembly ${item.current} · Up to date`;
    }
    if (item?.state === 'newer' && item.current) {
      return `Assembly ${item.current} · Ahead of release`;
    }
    if (isLocal && import.meta.env.DEV) {
      return 'Development build · Frontend edits hot reload';
    }
    if (machine.version) return `Assembly ${machine.version}`;
    return 'Up to date';
  }

  function describeTrack1(machine: MachineSummary | null): string {
    const auto = machine?.autoToolsStatus;
    if (!auto) return 'Tool updates run quietly with zero app restarts';
    if (auto.running) return auto.currentLabel || auto.summary || 'Updating background tools…';
    if (auto.error) return auto.error;
    if (auto.deferredCount > 0) {
      return `${auto.summary || 'All idle tools current'} · ${auto.deferredCount} deferred while active`;
    }
    return auto.summary || 'All idle tools up to date';
  }

  async function togglePref(key: string, next: boolean): Promise<void> {
    errorNote = '';
    try {
      await preferencesStore.set(key, next);
    } catch (error) {
      if (!isSocketAbort(error)) errorNote = presentError(error).summary;
    }
  }

  async function handleCheckAllMachines(): Promise<void> {
    if (checkingAll) return;
    const signal = scope.next();
    checkingAll = true;
    statusNote = '';
    errorNote = '';
    try {
      await checkLocalDesktopUpdate({ signal });
      for (const remote of remoteMachines) {
        if (signal.aborted) return;
        if (isMachineConnected(remote)) {
          await checkMachineUpdates(remote.name, { signal });
        }
      }
      if (!signal.aborted) statusNote = 'Checked all connected machines.';
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorNote = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) checkingAll = false;
    }
  }

  async function handleDownload(machineName: string, isLocal: boolean): Promise<void> {
    if (busyKey !== null) return;
    const key = `dl:${machineName}`;
    const signal = scope.next();
    busyKey = key;
    statusNote = '';
    errorNote = '';
    try {
      await startMachineUpdates({ machine: isLocal ? undefined : machineName, signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) errorNote = presentError(error).summary;
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleRequestApply(machineParam: string | undefined): Promise<void> {
    if (busyKey !== null) return;
    const key = `apply:${machineParam ?? 'all'}`;
    const signal = scope.next();
    busyKey = key;
    statusNote = '';
    errorNote = '';
    safetyError = '';
    try {
      const preview = await previewUpdatesApply(
        machineParam ? { machine: machineParam } : {},
        { signal }
      );
      if (signal.aborted) return;
      if (preview.canApplyImmediately) {
        await applyUpdatesAll(
          { ...(machineParam ? { machine: machineParam } : {}), mode: 'now_if_idle' },
          { signal }
        );
      } else {
        safetyPreview = { machine: machineParam, data: preview };
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) errorNote = presentError(error).summary;
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleSafetyChoice(
    mode: 'wait_idle' | 'idle_only' | 'now_if_idle',
    allowCloseTerminals = false
  ): Promise<void> {
    if (!safetyPreview || safetyBusy) return;
    const targetMachine = safetyPreview.machine;
    const signal = scope.next();
    safetyBusy = true;
    safetyError = '';
    try {
      await applyUpdatesAll(
        {
          ...(targetMachine ? { machine: targetMachine } : {}),
          mode,
          ...(allowCloseTerminals ? { allowCloseTerminals: true } : {})
        },
        { signal }
      );
      if (!signal.aborted) safetyPreview = null;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        safetyError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) safetyBusy = false;
    }
  }

  async function handleCancelDownload(machineName: string): Promise<void> {
    if (busyKey !== null) return;
    const key = `cancel:${machineName}`;
    const signal = scope.next();
    busyKey = key;
    try {
      await cancelMachineUpdates({ machine: machineName, signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) errorNote = presentError(error).summary;
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleCancelWait(machineName: string): Promise<void> {
    if (busyKey !== null) return;
    const key = `cancel-wait:${machineName}`;
    const signal = scope.next();
    busyKey = key;
    try {
      await cancelUpdatesApplyWait({ machine: machineName }, { signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) errorNote = presentError(error).summary;
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }

  async function handleConnectRemote(machineName: string): Promise<void> {
    if (busyKey !== null) return;
    const key = `conn:${machineName}`;
    const signal = scope.next();
    busyKey = key;
    try {
      await connectMachine(machineName, { signal });
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) errorNote = presentError(error).summary;
    } finally {
      if (busyKey === key) busyKey = null;
    }
  }
</script>

{#if rowId === 'updates-auto-tools'}
  <Switch
    checked={autoToolsEnabled}
    aria-label="Automatic tool updates"
    onCheckedChange={(checked) => void togglePref(PREFERENCE_KEYS.autoUpdateTools, checked)}
  />
{:else if rowId === 'updates-background-app'}
  <Switch
    checked={autoDownloadEnabled}
    aria-label="Background app updates"
    onCheckedChange={(checked) => void togglePref(PREFERENCE_KEYS.autoDownloadUpdates, checked)}
  />
{:else if rowId === 'updates-machines'}
  <div class="flex flex-col gap-3" data-testid="updates-machines-panel">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <span class="text-[12px] text-[var(--color-text-3)]">
        {machineRows.length} {machineRows.length === 1 ? 'machine' : 'machines'} tracked
      </span>
      <div class="flex items-center gap-2">
        {#if readyMachineCount > 1}
          <Button
            variant="default"
            size="sm"
            disabled={busyKey !== null}
            onclick={() => void handleRequestApply(undefined)}
          >
            Update all ready ({readyMachineCount})
          </Button>
        {/if}
        <Button
          variant="secondary"
          size="sm"
          disabled={checkingAll || busyKey !== null}
          onclick={() => void handleCheckAllMachines()}
          data-testid="check-all-machines-btn"
        >
          {#if checkingAll}
            <WorkingSpinner size={12} />Checking…
          {:else}
            <RefreshCw class="size-3.5" aria-hidden="true" />Check all machines
          {/if}
        </Button>
      </div>
    </div>

    <div class="border-border/60 divide-border/50 flex flex-col divide-y rounded-lg border">
      {#each machineRows as row (row.name)}
        {@const machine = row.machine}
        {@const connected = row.isLocal || Boolean(machine && isMachineConnected(machine))}
        {@const staged = isMachineStaged(machine)}
        {@const behind = isMachineBehind(machine, row.isLocal)}
        {@const activeCount = machine?.localActiveRuns ?? 0}
        {@const terminalCount = machine?.localOpenTerminals ?? 0}
        <div
          class="flex flex-col gap-2 px-3 py-2.5"
          data-testid={`updates-machine-row-${row.name}`}
        >
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex min-w-0 flex-1 flex-col gap-0.5">
              <div class="flex flex-wrap items-center gap-1.5">
                {#if row.isLocal}
                  <Laptop class="size-3.5 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
                {:else}
                  <Server class="size-3.5 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
                {/if}
                <span class="text-[13px] font-semibold">{row.label}</span>
                <Chip tone={connected ? (row.isLocal || staged ? 'good' : 'neutral') : 'neutral'}>
                  {row.isLocal ? 'Local' : connected ? 'Connected' : 'Offline'}
                </Chip>
                {#if activeCount > 0}
                  <Chip tone="attention">{activeCount} active</Chip>
                {/if}
                {#if terminalCount > 0}
                  <Chip tone="neutral">{terminalCount} {terminalCount === 1 ? 'terminal' : 'terminals'}</Chip>
                {/if}
              </div>
              <span class="text-[12px] text-[var(--color-text-2)]">
                {describeMachineTrack2(machine, row.isLocal)}
              </span>
              <span class="text-[11.5px] text-[var(--color-text-3)]">
                {describeTrack1(machine)}
              </span>
            </div>

            <div class="flex shrink-0 items-center gap-2">
              {#if !connected}
                <Button
                  variant="secondary"
                  size="sm"
                  disabled={busyKey !== null}
                  onclick={() => void handleConnectRemote(row.name)}
                >
                  Connect
                </Button>
              {:else if machine?.applyWaitingIdle}
                <Button
                  variant="ghost"
                  size="sm"
                  disabled={busyKey !== null}
                  onclick={() => void handleCancelWait(row.name)}
                >
                  Cancel wait
                </Button>
              {:else if machine?.updating}
                {#if machine.updateCancellable}
                  <Button
                    variant="ghost"
                    size="sm"
                    disabled={busyKey !== null}
                    onclick={() => void handleCancelDownload(row.name)}
                  >
                    Cancel
                  </Button>
                {/if}
              {:else if staged}
                <Button
                  variant="default"
                  size="sm"
                  disabled={busyKey !== null}
                  onclick={() => void handleRequestApply(row.name)}
                  data-testid={`apply-machine-update-${row.name}`}
                >
                  {row.isLocal ? 'Update & Restart' : 'Update remote'}
                </Button>
              {:else if behind}
                <Button
                  variant="secondary"
                  size="sm"
                  disabled={busyKey !== null}
                  onclick={() => void handleDownload(row.name, row.isLocal)}
                >
                  Download update
                </Button>
              {/if}
            </div>
          </div>

          {#if machine?.updating && typeof machine.updatePercent === 'number'}
            <div class="h-1.5 w-full overflow-hidden rounded-full bg-white/10">
              <div
                class="bg-[var(--color-accent)] h-full rounded-full transition-[width] duration-150"
                style:width={`${Math.max(0, Math.min(100, machine.updatePercent))}%`}
              ></div>
            </div>
          {/if}
        </div>
      {/each}
    </div>

    {#if statusNote}
      <p class="text-[12px] text-[var(--color-text-2)]">{statusNote}</p>
    {/if}
    {#if errorNote}
      <p class="text-[12px] text-rose-400">{errorNote}</p>
    {/if}
  </div>

  <UpdateSafetyGuardDialog
    preview={safetyPreview?.data ?? null}
    busy={safetyBusy}
    error={safetyError}
    onApplyWaitIdle={() => void handleSafetyChoice('wait_idle')}
    onApplyIdleOnly={() => void handleSafetyChoice('idle_only')}
    onCloseTerminalsAndApply={() => void handleSafetyChoice('now_if_idle', true)}
    onCancel={() => {
      if (!safetyBusy) safetyPreview = null;
    }}
  />
{/if}

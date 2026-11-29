<script module lang="ts">
  const appUpdateUiState = $state({
    checking: false,
    installing: false,
    note: null as string | null
  });
</script>

<script lang="ts">
  /**
   * SettingsUpdatesControls.svelte — Updates section controls extracted cleanly
   * from `SettingsDialog.svelte`: desktop app update check/install backed by
   * `.NET` `machines` topic + `updates/*`, plus `ProviderUpdateControl` and
   * `ProviderCliUpdateControl`.
   */
  import { untrack } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import {
    ProviderCliUpdateControl,
    ProviderUpdateControl
  } from '@/features/provider-updates';
  import {
    fetchInstalledTools,
    isSocketAbort,
    restartUpdatedProviders,
    startMachineUpdates
  } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    rowId: 'app-update-check' | 'app-update-install' | 'provider-updates' | 'provider-cli-updates';
  }

  let { rowId }: Props = $props();

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  const localMachine = $derived(
    machineDirectoryStore.getByName('local') ??
      machineDirectoryStore.list.find((m) => m.local || m.kind === 'local' || !m.name) ??
      null
  );

  const desktopUpdate = $derived(
    (localMachine?.updates ?? []).find((item) => item.kind === 'desktop') ?? null
  );

  const canInstall = $derived(
    Boolean(localMachine?.restartReady) || desktopUpdate?.state === 'behind'
  );

  const statusMessage = $derived.by(() => {
    if (appUpdateUiState.note) return appUpdateUiState.note;
    if (localMachine?.restartNote) return localMachine.restartNote;
    if (localMachine?.updateNote) return localMachine.updateNote;
    if (localMachine?.restartReady) {
      return `Assembly ${localMachine.restartReady} is ready to install.`;
    }
    if (desktopUpdate?.state === 'behind' && desktopUpdate.wanted) {
      return `Assembly ${desktopUpdate.wanted} is ready to install.`;
    }
    if (desktopUpdate?.state === 'current' && desktopUpdate.current) {
      return `Desktop ${desktopUpdate.current} matches the latest published release.`;
    }
    if (import.meta.env.DEV) {
      return 'Development build: frontend edits hot reload; check adapter updates below.';
    }
    return '';
  });

  async function handleCheckAppUpdate(): Promise<void> {
    if (appUpdateUiState.checking || appUpdateUiState.installing) return;
    const signal = scope.next();
    appUpdateUiState.checking = true;
    appUpdateUiState.note = 'Checking for updates…';
    try {
      await fetchInstalledTools({ signal });
      if (signal.aborted) return;
      if (desktopUpdate?.state === 'behind' && desktopUpdate.wanted) {
        appUpdateUiState.note = `Assembly ${desktopUpdate.wanted} is ready to install.`;
      } else if (desktopUpdate?.current) {
        appUpdateUiState.note = `Desktop ${desktopUpdate.current} is up to date.`;
      } else {
        appUpdateUiState.note = import.meta.env.DEV
          ? 'Development build: this checkout supplies the desktop app.'
          : 'Desktop update status refreshed.';
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        appUpdateUiState.note = error instanceof Error ? error.message : String(error);
      }
    } finally {
      appUpdateUiState.checking = false;
    }
  }

  async function handleInstallAppUpdate(): Promise<void> {
    if (!canInstall || appUpdateUiState.installing) return;
    const signal = scope.next();
    appUpdateUiState.installing = true;
    appUpdateUiState.note = localMachine?.restartReady
      ? 'Restarting Assembly…'
      : 'Downloading and verifying the update…';
    try {
      if (localMachine?.restartReady) {
        await restartUpdatedProviders({ signal });
      } else {
        await startMachineUpdates({ signal });
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        appUpdateUiState.note = error instanceof Error ? error.message : String(error);
      }
    } finally {
      appUpdateUiState.installing = false;
    }
  }
</script>

{#if rowId === 'app-update-check'}
  <div class="flex flex-col items-end gap-1.5">
    <Button
      variant="secondary"
      size="sm"
      disabled={appUpdateUiState.checking || appUpdateUiState.installing || Boolean(localMachine?.updating)}
      onclick={() => void handleCheckAppUpdate()}
    >
      {#if appUpdateUiState.checking}
        <WorkingSpinner size={12} />Checking…
      {:else}
        Check now
      {/if}
    </Button>
    {#if statusMessage}
      <p class="text-right text-[12px] leading-[1.4] text-[var(--color-text-2)]">
        {statusMessage}
      </p>
    {/if}
  </div>
{:else if rowId === 'app-update-install'}
  <Button
    variant="secondary"
    size="sm"
    disabled={!canInstall || appUpdateUiState.installing || Boolean(localMachine?.restarting)}
    onclick={() => void handleInstallAppUpdate()}
  >
    {#if appUpdateUiState.installing || localMachine?.restarting}
      <WorkingSpinner size={12} />Installing…
    {:else}
      Install and restart
    {/if}
  </Button>
{:else if rowId === 'provider-updates'}
  <ProviderUpdateControl />
{:else if rowId === 'provider-cli-updates'}
  <ProviderCliUpdateControl />
{/if}

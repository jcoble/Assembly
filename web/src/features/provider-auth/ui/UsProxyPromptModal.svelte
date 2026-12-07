<!--
  UsProxyPromptModal.svelte — Top-layer opt-in US proxy prompt opened when a live turn hits
  `region_blocked` or when the user clicks "Route via US Proxy…" on the error notice.
  Renders above Chat (`data-occludes-chat`) and never retries blindly when proxy setup fails.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Globe from '@lucide/svelte/icons/globe';
  import Settings from '@lucide/svelte/icons/settings';
  import {
    isSocketAbort,
    readProviderProxyStatus,
    saveProviderProxyMode,
    type ProviderProxyMode,
    type ProviderProxyStatusDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { retryRegionBlockedPrompt } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as Dialog from '@/shared/ui/dialog';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { usProxyPromptModalStore } from '../model/usProxyPromptModalStore.svelte';

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  const target = $derived(usProxyPromptModalStore.target);
  let status = $state<ProviderProxyStatusDto | null>(null);
  let selectedMode = $state<ProviderProxyMode>('auto');
  let loading = $state(false);
  let saving = $state(false);
  let errorText = $state('');

  const transportLabel = $derived.by(() => {
    if (!status) return 'Auto (Tailscale or SSH tunnel)';
    if (status.active && status.activeTransport === 'tailscale') return 'Tailscale';
    if (status.active && status.activeTransport === 'ssh') return 'SSH reverse tunnel';
    if (status.tailscaleRunning) return 'Tailscale (falls back to SSH tunnel)';
    return 'SSH reverse tunnel';
  });

  const canEnableProxy = $derived(Boolean(target?.isRemote) && (status === null || status.isRemote));

  async function loadStatus(machine: string, provider: string): Promise<void> {
    const signal = scope.next();
    loading = true;
    errorText = '';
    try {
      const next = await readProviderProxyStatus({ machine, provider }, { signal });
      if (signal.aborted) return;
      status = next;
      selectedMode = next.mode === 'off' ? 'auto' : next.mode;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorText = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  $effect(() => {
    const activeTarget = target;
    if (!activeTarget) {
      status = null;
      errorText = '';
      saving = false;
      loading = false;
      return;
    }
    untrack(() => {
      selectedMode = 'auto';
      void loadStatus(activeTarget.machine, activeTarget.provider);
    });
  });

  async function handleEnableAndRetry(): Promise<void> {
    if (!target || saving || !canEnableProxy) return;
    const signal = scope.next();
    saving = true;
    errorText = '';
    try {
      const modeToSave: ProviderProxyMode = selectedMode === 'off' ? 'auto' : selectedMode;
      const updated = await saveProviderProxyMode(
        { machine: target.machine, provider: target.provider, mode: modeToSave },
        { signal }
      );
      if (signal.aborted) return;
      status = updated;
      if (!updated.active) {
        errorText = updated.lastError ?? 'US proxy tunnel could not be established.';
        return;
      }
      const sessionId = target.sessionId;
      usProxyPromptModalStore.close();
      if (sessionId) {
        retryRegionBlockedPrompt(sessionId);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorText = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) saving = false;
    }
  }

  function handleOpenSettings(): void {
    usProxyPromptModalStore.close();
    workbenchNavigationStore.openFullFrame('settings', 'plugins');
  }
</script>

<Dialog.Root
  open={target !== null}
  onOpenChange={(next) => {
    if (!next && !saving) usProxyPromptModalStore.close();
  }}
>
  {#if target}
    <Dialog.Content class="max-w-[480px]" data-occludes-chat="">
      <Dialog.Header>
        <div class="flex items-center gap-2.5">
          <ProviderIcon icon={target.icon} size={16} />
          <div class="flex flex-col">
            <Dialog.Title>
              {canEnableProxy
                ? `Route ${target.providerName} through this computer?`
                : `${target.providerName} isn’t available in this region`}
            </Dialog.Title>
            <Dialog.Description>{target.machineLabel} · Regional access blocked</Dialog.Description>
          </div>
        </div>
      </Dialog.Header>

      <div class="flex flex-col gap-3 py-1 text-[13px] text-[var(--color-text-2)]">
        {#if canEnableProxy}
          <p class="leading-relaxed">
            {target.providerName} rejected this model request from <span class="font-medium text-[var(--color-text-1)]">{target.machineLabel}</span>.
            Assembly can open a scoped, authenticated HTTPS proxy on this computer so only {target.providerName}
            traffic routes through your local connection.
          </p>

          <div class="border-border/70 bg-background/50 flex flex-col gap-2 rounded-lg border p-3">
            <div class="flex items-center justify-between gap-2">
              <span class="flex items-center gap-1.5 text-[12px] font-medium text-[var(--color-text-1)]">
                <Globe class="size-3.5 text-[var(--color-text-3)]" aria-hidden="true" />
                Transport
              </span>
              {#if loading}
                <span class="flex items-center gap-1.5 text-[11.5px] text-[var(--color-text-3)]">
                  <WorkingSpinner size={11} />Checking…
                </span>
              {:else}
                <Chip tone={status?.active ? 'good' : 'neutral'} class="text-[11px]">
                  {transportLabel}
                </Chip>
              {/if}
            </div>

            <div class="flex flex-wrap gap-1.5">
              {#each ['auto', 'tailscale', 'ssh'] as mode (mode)}
                <Button
                  variant={selectedMode === mode ? 'secondary' : 'ghost'}
                  size="xs"
                  disabled={saving}
                  onclick={() => (selectedMode = mode as ProviderProxyMode)}
                >
                  {mode === 'auto' ? 'Auto' : mode === 'tailscale' ? 'Tailscale' : 'SSH tunnel'}
                </Button>
              {/each}
            </div>

            {#if status && !loading}
              <p class="text-[11.5px] text-[var(--color-text-3)]">
                {#if status.tailscaleRunning}
                  Tailscale detected ({status.tailscaleIp ?? '100.x'}). Auto prefers Tailscale and falls back to SSH.
                {:else}
                  Tailscale is not active on this computer. Auto uses an isolated SSH reverse tunnel.
                {/if}
              </p>
            {/if}
          </div>
        {:else}
          <p class="leading-relaxed">
            {target.providerName} rejected this model request on this computer. The in-app US proxy routes
            remote machines through this computer; for local runs, connect this computer to a US VPN or
            Tailscale exit node and retry.
          </p>
        {/if}

        {#if errorText}
          <p class="text-destructive text-[12px] leading-snug">{errorText}</p>
        {/if}
      </div>

      <Dialog.Footer class="flex flex-wrap items-center justify-end gap-2 pt-2">
        <Button variant="ghost" size="sm" disabled={saving} onclick={() => usProxyPromptModalStore.close()}>
          Not now
        </Button>
        <Button variant="secondary" size="sm" disabled={saving} onclick={handleOpenSettings}>
          <Settings class="size-3.5" aria-hidden="true" />
          Open Settings
        </Button>
        {#if canEnableProxy}
          <Button variant="default" size="sm" disabled={saving || loading} onclick={() => void handleEnableAndRetry()}>
            {#if saving}
              <WorkingSpinner size={12} />Enabling…
            {:else}
              Enable &amp; Retry
            {/if}
          </Button>
        {/if}
      </Dialog.Footer>
    </Dialog.Content>
  {/if}
</Dialog.Root>

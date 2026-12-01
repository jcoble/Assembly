<script lang="ts">
  import { untrack } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { providerDirectoryStore } from '@/entities/provider';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    cancelProviderUpdates,
    checkForProviderUpdates,
    createProviderUpdateState,
    installProviderUpdates,
    providerUpdateState,
    providerVersionLine,
    syncProviderUpdateStatusFromMachine
  } from '../model/providerUpdateStore.svelte';
  import RestartProvidersButton from './RestartProvidersButton.svelte';

  let {
    profileId = undefined,
    machineName = undefined,
    providerId = undefined
  }: { profileId?: string; machineName?: string; providerId?: string } = $props();
  const remoteState = createProviderUpdateState();
  const updateState = $derived(profileId ? remoteState : providerUpdateState);
  const scope = createAbortScope();

  function matchesProvider(adapterId: string, filterId: string | undefined): boolean {
    if (!filterId) return true;
    const target = filterId.toLowerCase();
    const candidate = adapterId.toLowerCase();
    return candidate === target || candidate.startsWith(`${target}-`);
  }

  const visibleProviders = $derived(
    (updateState.status?.providers ?? []).filter((entry) => matchesProvider(entry.provider, providerId))
  );
  const scopedHidden = $derived(
    Boolean(providerId) && updateState.status !== null && visibleProviders.length === 0
  );

  $effect(() =>
    untrack(() => {
      if (profileId || updateState.phase === 'idle') {
        void checkForProviderUpdates(scope.next(), updateState, profileId);
      }
      return () => scope.dispose();
    })
  );

  // Sync live updates pushed by `.NET` on the `machines` topic.
  $effect(() => {
    void machineDirectoryStore.list;
    untrack(() => {
      syncProviderUpdateStatusFromMachine(updateState, profileId);
    });
  });

  const resolveLabel = (id: string): string => providerDirectoryStore.displayNameFor(id);
</script>

{#if !scopedHidden}
<div class="flex flex-col {providerId ? 'items-start' : 'items-end'} gap-1.5">
  {#if profileId && !providerId}<span class="text-[12px]">Provider adapters · {machineName ?? profileId}</span>{/if}
  {#if providerId}
    <div class="flex w-full flex-wrap items-center justify-between gap-2">
      <span class="text-[12px] font-medium text-[var(--color-text-2)]">ACP adapter</span>
      <div class="flex items-center gap-2">
        <Button
          variant="secondary"
          size="xs"
          disabled={updateState.phase === 'checking' || updateState.phase === 'installing'}
          onclick={() => void checkForProviderUpdates(scope.next(), updateState, profileId)}
        >
          {#if updateState.phase === 'checking'}
            <WorkingSpinner size={11} />Checking…
          {:else}
            Check adapter
          {/if}
        </Button>
        {#if updateState.status?.updating && updateState.status?.cancellable}
          <Button
            variant="ghost"
            size="xs"
            onclick={() => void cancelProviderUpdates(scope.signal, updateState)}
          >
            Cancel
          </Button>
        {/if}
        <RestartProvidersButton {updateState} {profileId} />
      </div>
    </div>
  {:else}
    <div class="flex items-center gap-2">
      <Button
        variant="secondary"
        size="sm"
        disabled={updateState.phase === 'checking' || updateState.phase === 'installing'}
        onclick={() => void checkForProviderUpdates(scope.next(), updateState, profileId)}
      >
        {#if updateState.phase === 'checking'}
          <WorkingSpinner size={12} />Checking…
        {:else}
          Check now
        {/if}
      </Button>
      {#if updateState.status?.updating && updateState.status?.cancellable}
        <Button
          variant="ghost"
          size="sm"
          onclick={() => void cancelProviderUpdates(scope.signal, updateState)}
        >
          Cancel
        </Button>
      {/if}
      <RestartProvidersButton {updateState} {profileId} />
    </div>
  {/if}
  {#if updateState.status}
    {#each visibleProviders as provider (provider.provider)}
      <div class="flex items-center gap-2 text-[12px]">
        {#if updateState.installingProvider === provider.provider}
          <span
            class="inline-flex"
            role="status"
            aria-label={`Downloading ${resolveLabel(provider.provider)} adapter`}
          >
            <WorkingSpinner size={12} />
          </span>
        {/if}
        <span>{providerVersionLine(provider, resolveLabel)}</span>
        {#if provider.updateAvailable}
          <Button
            variant="secondary"
            size={providerId ? 'xs' : 'sm'}
            disabled={updateState.phase === 'installing'}
            onclick={() =>
              void installProviderUpdates(provider.provider, scope.signal, updateState, profileId)}
          >
            {updateState.installingProvider === provider.provider
              ? 'Installing…'
              : !provider.currentVersion
                ? 'Install'
                : provider.availableVersion && provider.currentVersion === provider.availableVersion
                  ? 'Refresh'
                  : 'Update'}
          </Button>
        {/if}
      </div>
    {/each}
  {/if}
  {#if updateState.message && (!providerId || updateState.phase === 'error' || updateState.phase === 'installing' || updateState.phase === 'restart')}
    <p
      class="{providerId
        ? 'text-left'
        : 'max-w-[360px] text-right'} text-[12px] leading-[1.4] text-[var(--color-text-2)]"
    >
      {updateState.message}
    </p>
  {/if}
</div>
{/if}

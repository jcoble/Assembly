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

  let { profileId, machineName }: { profileId?: string; machineName?: string } = $props();
  const remoteState = createProviderUpdateState();
  const updateState = $derived(profileId ? remoteState : providerUpdateState);
  const scope = createAbortScope();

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

<div class="flex flex-col items-end gap-1.5">
  {#if profileId}<span class="text-[12px]">Provider adapters · {machineName}</span>{/if}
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
  {#if updateState.status}
    {#each updateState.status.providers as provider (provider.provider)}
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
            size="sm"
            disabled={updateState.phase === 'installing'}
            onclick={() =>
              void installProviderUpdates(provider.provider, scope.signal, updateState, profileId)}
          >
            {updateState.installingProvider === provider.provider
              ? 'Installing…'
              : provider.currentVersion
                ? 'Update'
                : 'Install'}
          </Button>
        {/if}
      </div>
    {/each}
  {/if}
  {#if updateState.message}
    <p class="max-w-[360px] text-right text-[12px] leading-[1.4] text-[var(--color-text-2)]">
      {updateState.message}
    </p>
  {/if}
</div>

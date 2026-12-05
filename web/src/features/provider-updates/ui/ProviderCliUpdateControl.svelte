<script lang="ts">
  import { untrack } from 'svelte';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    checkProviderClis,
    updateProviderCli,
    type CliUpdateState
  } from '../model/providerCliUpdateStore.svelte';

  let {
    profileId = undefined,
    machineName = undefined,
    providerId = undefined
  }: { profileId?: string; machineName?: string; providerId?: string } = $props();
  const resolvedMachineName = $derived(machineName ?? providerOpsStore.localMachineLabel);
  const cliState = $state<CliUpdateState>({
    checking: false,
    updating: null,
    statuses: [],
    message: ''
  });
  const scope = createAbortScope();

  const visibleClis = $derived(
    providerId
      ? cliState.statuses.filter((cli) => cli.provider.toLowerCase() === providerId.toLowerCase())
      : cliState.statuses
  );
  const isSelfManagedOnly = $derived(
    visibleClis.length > 0 && visibleClis.every((cli) => cli.comparison === 'self_managed')
  );

  $effect(() =>
    untrack(() => {
      void checkProviderClis(cliState, scope.next(), profileId);
      return () => scope.dispose();
    })
  );
</script>

<div class="flex flex-col {providerId ? 'items-start' : 'items-end'} gap-1.5 py-1">
  {#if providerId}
    <div class="flex w-full flex-wrap items-center justify-between gap-2">
      <span class="text-[12px] font-medium text-[var(--color-text-2)]">
        CLI · {resolvedMachineName}
      </span>
      <Button
        variant="secondary"
        size="xs"
        disabled={cliState.checking || cliState.updating !== null}
        onclick={() => void checkProviderClis(cliState, scope.next(), profileId)}
      >
        {#if cliState.checking}
          <WorkingSpinner size={11} />Reading…
        {:else}
          Check CLI
        {/if}
      </Button>
    </div>
  {:else}
    <span class="text-[12px]">Provider CLIs · {resolvedMachineName}</span>
    <Button
      variant="secondary"
      size="sm"
      disabled={cliState.checking || cliState.updating !== null}
      onclick={() => void checkProviderClis(cliState, scope.next(), profileId)}
    >
      {#if cliState.checking}
        <WorkingSpinner size={12} />Reading versions…
      {:else}
        Read CLI versions
      {/if}
    </Button>
  {/if}
  {#each visibleClis as cli (cli.provider)}
    {@const isUpToDate =
      cli.comparison === 'current' ||
      cli.comparison === 'up_to_date' ||
      cli.comparison === 'ahead'}
    {@const hasUpdate = cli.comparison === 'update_available'}
    <div class="flex flex-wrap items-center gap-2 text-[12px]">
      <span>
        {cli.label || providerDirectoryStore.displayNameFor(cli.provider)}: {cli.version ??
          'Unavailable'}
        {#if cli.availableVersion && hasUpdate}
          → {cli.availableVersion}
        {/if}
      </span>
      {#if isUpToDate}
        <Chip tone="good" class="text-[11px]">Up to date</Chip>
      {:else if hasUpdate}
        <Button
          variant="default"
          size={providerId ? 'xs' : 'sm'}
          disabled={cliState.checking || cliState.updating !== null || !cli.version}
          onclick={() => void updateProviderCli(cli.provider, cliState, scope.signal, profileId)}
        >
          {#if cliState.updating === cli.provider}
            <WorkingSpinner size={12} />Updating…
          {:else}
            Update CLI
          {/if}
        </Button>
      {:else if cli.version}
        <Button
          variant="ghost"
          size={providerId ? 'xs' : 'sm'}
          disabled={cliState.checking || cliState.updating !== null}
          onclick={() => void updateProviderCli(cli.provider, cliState, scope.signal, profileId)}
        >
          {#if cliState.updating === cli.provider}
            <WorkingSpinner size={12} />Checking…
          {:else}
            Check for update
          {/if}
        </Button>
      {/if}
    </div>
    {#if cli.error}
      <p
        class="{providerId ? 'text-left' : 'max-w-[360px] text-right'} text-[12px] text-destructive"
        role="alert"
      >
        {cli.error}
      </p>
    {/if}
  {/each}
  <p
    class="{providerId
      ? 'text-left'
      : 'max-w-[360px] text-right'} text-[11.5px] text-[var(--color-text-3)]"
  >
    {#if isSelfManagedOnly}
      Updates this provider's CLI and built-in ACP server together.
    {:else}
      CLI updates are separate from ACP adapters and Assembly.
    {/if}
  </p>
  {#if cliState.message}
    <p
      class="{providerId ? 'text-left' : 'max-w-[360px] text-right'} text-[12px] text-[var(--color-text-2)]"
      role="status"
    >
      {cliState.message}
    </p>
  {/if}
</div>

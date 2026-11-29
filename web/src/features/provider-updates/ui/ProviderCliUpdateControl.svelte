<script lang="ts">
  import { untrack } from 'svelte';
  import { providerDirectoryStore } from '@/entities/provider';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    checkProviderClis,
    updateProviderCli,
    type CliUpdateState
  } from '../model/providerCliUpdateStore.svelte';

  let { profileId, machineName = 'This Mac' }: { profileId?: string; machineName?: string } =
    $props();
  const cliState = $state<CliUpdateState>({
    checking: false,
    updating: null,
    statuses: [],
    message: ''
  });
  const scope = createAbortScope();

  $effect(() =>
    untrack(() => {
      void checkProviderClis(cliState, scope.next(), profileId);
      return () => scope.dispose();
    })
  );
</script>

<div class="flex flex-col items-end gap-1.5 py-2">
  <span class="text-[12px]">Provider CLIs · {machineName}</span>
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
  {#each cliState.statuses as cli (cli.provider)}
    <div class="flex items-center gap-2 text-[12px]">
      <span>
        {cli.label || providerDirectoryStore.displayNameFor(cli.provider)}: {cli.version ??
          'Unavailable'}
        {#if cli.availableVersion && cli.comparison === 'update_available'}
          → {cli.availableVersion}
        {/if}
      </span>
      <Button
        variant="secondary"
        size="sm"
        disabled={cliState.checking || cliState.updating !== null || !cli.version}
        onclick={() => void updateProviderCli(cli.provider, cliState, scope.signal, profileId)}
      >
        {#if cliState.updating === cli.provider}
          <WorkingSpinner size={12} />Updating…
        {:else}
          Update CLI
        {/if}
      </Button>
    </div>
    {#if cli.error}
      <p class="max-w-[360px] text-right text-[12px]" role="alert">{cli.error}</p>
    {/if}
  {/each}
  <p class="max-w-[360px] text-right text-[12px] text-[var(--color-text-2)]">
    CLI updates are separate from ACP adapters and Assembly. Bundled runtimes update with their
    adapter.
  </p>
  {#if cliState.message}
    <p class="max-w-[360px] text-right text-[12px]" role="status">{cliState.message}</p>
  {/if}
</div>

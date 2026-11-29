<!-- Settings → Plugins and Providers: this machine's providers, then each connected remote machine's. -->
<script lang="ts">
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import MachineProviders from './MachineProviders.svelte';

  const localMachine = $derived(
    machineDirectoryStore.getByName('local') ??
      machineDirectoryStore.list.find((m) => m.local || m.kind === 'local' || !m.name) ??
      undefined
  );

  const remotes = $derived(
    machineDirectoryStore.list.filter(
      (machine) =>
        !machine.local &&
        machine.kind !== 'local' &&
        Boolean(machine.name) &&
        isMachineConnected(machine)
    )
  );
</script>

<div class="flex flex-col gap-4 p-3" data-testid="provider-list">
  <MachineProviders machine={localMachine} />
  {#each remotes as machine (machine.name)}
    <MachineProviders {machine} />
  {/each}
  <p class="text-muted-foreground px-1 text-[13px]">
    May write, may prove and may judge appear once the provider test matrix records them. A provider
    that asks for sign-in only on its first message shows Ready until then.
  </p>
</div>

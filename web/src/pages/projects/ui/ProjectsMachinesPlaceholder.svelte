<!--
  ProjectsMachinesPlaceholder.svelte — clean slot inside the Projects Machines modal for the
  out-of-scope Mac Remote Connections track (`features/remote-connections/`).
-->
<script lang="ts">
  import Cloud from '@lucide/svelte/icons/cloud';
  import Laptop from '@lucide/svelte/icons/laptop';

  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { providerOpsStore } from '@/entities/provider';
  import type { ProjectMachineProfile } from '../model/projects';

  interface Props {
    profiles: ProjectMachineProfile[];
    onClose: () => void;
  }

  let { profiles, onClose }: Props = $props();
</script>

<div class="flex flex-col gap-4 p-5" data-testid="projects-machines-placeholder">
  <div class="flex flex-col gap-1">
    <h3 class="m-0 text-[16px] font-semibold text-foreground">Remote machines</h3>
    <p class="m-0 text-[13px] text-muted-foreground">
      Adding and editing SSH remote machines mounts here from the Remote Connections track. Existing
      saved machines can already be connected, disconnected, and browsed from the Machines pane.
    </p>
  </div>

  <div class="flex flex-col gap-1.5 rounded-lg border border-border p-3">
    <div class="flex items-center gap-2 py-1 text-[13px]">
      <Laptop class="size-4 shrink-0 text-muted-foreground" />
      <span class="font-medium">{providerOpsStore.localMachineLabel}</span>
      <Chip tone="good" class="ml-auto">Local</Chip>
    </div>
    {#if profiles.length === 0}
      <p class="m-0 pt-1 text-[13px] text-muted-foreground">No remote machines saved yet.</p>
    {:else}
      {#each profiles as profile (profile.id)}
        <div class="flex items-center gap-2 border-t border-border pt-2 text-[13px]">
          <Cloud class="size-4 shrink-0 text-muted-foreground" />
          <div class="flex min-w-0 flex-1 flex-col">
            <span class="truncate font-medium">{profile.name}</span>
            {#if profile.sshTarget}
              <span class="truncate text-xs text-muted-foreground">{profile.sshTarget}</span>
            {/if}
          </div>
          <Chip tone={profile.connected ? 'good' : 'neutral'}>
            {profile.connected ? 'Connected' : 'Disconnected'}
          </Chip>
        </div>
      {/each}
    {/if}
  </div>

  <div class="flex justify-end">
    <Button variant="ghost" size="sm" onclick={onClose}>Close</Button>
  </div>
</div>

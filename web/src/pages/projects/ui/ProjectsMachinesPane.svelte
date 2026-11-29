<!--
  ProjectsMachinesPane.svelte — the Machines pane of ProjectsScreen.svelte.
  Split out to keep ProjectsScreen.svelte well within the 600-line ceiling while keeping
  the exact 1:1 markup and styling of mac-command-bar.
-->
<script lang="ts">
  import Cloud from '@lucide/svelte/icons/cloud';
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Plus from '@lucide/svelte/icons/plus';

  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { ListRow } from '@/shared/ui/list-row';

  interface MachineRow {
    id: string;
    name: string;
    connected: boolean;
  }

  interface Props {
    machines: readonly MachineRow[];
    selectedMachine: string | null;
    counts: Readonly<Record<string, number>>;
    openMenuKey: string | null;
    onSelectMachine: (id: string) => void;
    onMenuOpenChange: (key: string, next: boolean) => void;
    onToggleConnection: (id: string, connected: boolean) => void;
    onNewProjectHere: (id: string) => void;
    onAddFolderHere: (id: string) => void;
    onManageMachines: () => void;
  }

  let {
    machines,
    selectedMachine,
    counts,
    openMenuKey,
    onSelectMachine,
    onMenuOpenChange,
    onToggleConnection,
    onNewProjectHere,
    onAddFolderHere,
    onManageMachines
  }: Props = $props();
</script>

<section class="pane" aria-label="Machines">
  <h2 class="pane-title">Machines</h2>
  <div class="pane-list">
    {#each machines as entry (entry.id)}
      {@const menuKey = `machine:${entry.id}`}
      <ListRow
        data-testid="projects-machine"
        actionsLabel="Machine actions"
        selected={selectedMachine === entry.id}
        onclick={() => onSelectMachine(entry.id)}
      >
        <span
          class="dot"
          class:connected={entry.connected}
          aria-label={entry.connected ? 'Connected' : 'Disconnected'}
        ></span>
        {#if entry.id === 'local'}
          <Laptop class="size-4 shrink-0" />
        {:else}
          <Cloud class="size-4 shrink-0" />
        {/if}
        <span class="truncate">{entry.name}</span>
        <Chip tone="count" class="ml-auto mr-8">{counts[entry.id] ?? 0}</Chip>
        {#snippet actions()}
          <DropdownMenu.Root
            open={openMenuKey === menuKey}
            onOpenChange={(next) => onMenuOpenChange(menuKey, next)}
          >
            <DropdownMenu.Trigger>
              {#snippet child({ props })}
                <Button
                  {...props}
                  variant="ghost"
                  size="icon-sm"
                  aria-label={`Actions for ${entry.name}`}
                >
                  <Ellipsis />
                </Button>
              {/snippet}
            </DropdownMenu.Trigger>
            <DropdownMenu.Content class="w-44" align="end">
              {#if entry.id !== 'local'}
                <DropdownMenu.Item
                  onSelect={() => onToggleConnection(entry.id, entry.connected)}
                >
                  {entry.connected ? 'Disconnect' : 'Connect'}
                </DropdownMenu.Item>
              {/if}
              <DropdownMenu.Item onSelect={() => onNewProjectHere(entry.id)}>
                New project here…
              </DropdownMenu.Item>
              <DropdownMenu.Item onSelect={() => onAddFolderHere(entry.id)}>
                Add folder here…
              </DropdownMenu.Item>
              {#if entry.id !== 'local'}
                <DropdownMenu.Item onSelect={onManageMachines}>Manage…</DropdownMenu.Item>
              {/if}
            </DropdownMenu.Content>
          </DropdownMenu.Root>
        {/snippet}
      </ListRow>
    {/each}
  </div>
  <Button variant="ghost" size="sm" class="self-start" onclick={onManageMachines}>
    <Plus />Add machine
  </Button>
</section>

<style>
  .pane {
    display: flex;
    flex: 1 1 auto;
    flex-direction: column;
    gap: var(--space-3);
    min-height: 0;
    padding: var(--space-4);
    border-radius: 16px;
    background: var(--color-surface);
  }

  .pane-title {
    margin: 0;
    font-size: var(--text-heading);
    font-weight: var(--text-heading-weight);
  }

  .pane-list {
    display: flex;
    flex: 1 1 auto;
    flex-direction: column;
    gap: 2px;
    min-height: 0;
    overflow-y: auto;
  }

  .dot {
    width: 7px;
    height: 7px;
    flex: none;
    border-radius: 50%;
    background: var(--color-text-3);
  }

  .dot.connected {
    background: var(--color-accent);
  }
</style>

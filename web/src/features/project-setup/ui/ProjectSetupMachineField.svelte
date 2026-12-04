<!--
  ProjectSetupMachineField.svelte — Machine dropdown (`This Mac` + connected remotes)
  with `+ Add remote machine` action delegated via callback (zero cross-feature imports).
-->
<script lang="ts">
  import Cloud from '@lucide/svelte/icons/cloud';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Plus from '@lucide/svelte/icons/plus';

  import { Label } from '@/shared/ui/label';
  import * as Select from '@/shared/ui/select';

  export interface SetupMachineOption {
    id: string;
    name: string;
    sshTarget?: string | null;
    connected: boolean;
  }

  interface Props {
    value: string;
    remotes: readonly SetupMachineOption[];
    disabled?: boolean;
    onChange: (machineId: string) => void;
    onAddRemote?: () => void;
    onManageRemotes?: () => void;
  }

  let { value, remotes, disabled = false, onChange, onAddRemote, onManageRemotes }: Props = $props();

  const isMac =
    typeof navigator !== 'undefined' && /Mac/i.test(navigator.platform || navigator.userAgent);
  const localMachineLabel = isMac ? 'This Mac' : 'This machine';

  const selectedLabel = $derived.by(() => {
    if (value === 'local') return localMachineLabel;
    return remotes.find((r) => r.id === value)?.name ?? value;
  });

  const visibleRemotes = $derived(
    remotes.filter((r) => r.connected || r.id === value)
  );
</script>

<div class="flex min-w-0 flex-col gap-1.5">
  <div class="flex items-center justify-between gap-2">
    <Label>Machine</Label>
    <div class="flex items-center gap-3">
      {#if onManageRemotes && remotes.length > 0}
        <button
          type="button"
          class="manage-remote-link"
          {disabled}
          onclick={onManageRemotes}
        >
          Manage remotes
        </button>
      {/if}
      {#if onAddRemote}
        <button
          type="button"
          class="add-remote-link"
          {disabled}
          onclick={onAddRemote}
        >
          <Plus size={12} />
          <span>Add remote</span>
        </button>
      {/if}
    </div>
  </div>

  <Select.Root
    type="single"
    {value}
    onValueChange={(next) => {
      if (next) onChange(next);
    }}
    {disabled}
  >
    <Select.Trigger size="sm" class="w-full" aria-label="Machine" data-testid="setup-machine-select">
      <span class="flex min-w-0 items-center gap-2">
        {#if value === 'local'}
          <Laptop size={14} class="shrink-0 text-muted-foreground" />
        {:else}
          <Cloud size={14} class="shrink-0 text-muted-foreground" />
        {/if}
        <span class="truncate">{selectedLabel}</span>
      </span>
    </Select.Trigger>
    <Select.Content class="z-[320]" data-occludes-chat="">
      <Select.Item value="local" label={localMachineLabel}>
        <span class="flex items-center gap-2">
          <Laptop size={13} class="shrink-0 text-muted-foreground" />
          <span>{localMachineLabel}</span>
        </span>
      </Select.Item>
      {#each visibleRemotes as remote (remote.id)}
        <Select.Item value={remote.id} label={remote.name} disabled={!remote.connected}>
          <span class="flex min-w-0 flex-1 items-center gap-2">
            <Cloud size={13} class="shrink-0 text-muted-foreground" />
            <span class="truncate">{remote.name}</span>
            {#if !remote.connected}
              <span class="ml-auto text-[11px] text-muted-foreground">Offline</span>
            {/if}
          </span>
        </Select.Item>
      {/each}
    </Select.Content>
  </Select.Root>
</div>

<style>
  .add-remote-link {
    display: inline-flex;
    align-items: center;
    gap: 3px;
    border: none;
    background: transparent;
    padding: 0;
    color: var(--color-accent);
    font-size: 12px;
    font-weight: 500;
    cursor: pointer;
  }

  .add-remote-link:hover:not(:disabled) {
    text-decoration: underline;
  }

  .add-remote-link:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .manage-remote-link {
    border: none;
    background: transparent;
    padding: 0;
    color: var(--color-text-3);
    font-size: 12px;
    cursor: pointer;
  }

  .manage-remote-link:hover:not(:disabled) {
    color: var(--color-text);
    text-decoration: underline;
  }

  .manage-remote-link:disabled {
    opacity: 0.5;
    cursor: default;
  }
</style>

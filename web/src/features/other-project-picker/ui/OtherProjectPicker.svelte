<script lang="ts">
  /**
   * The right panel's "Open another project" control: a popover listing every project on
   * this machine and each connected machine (with their worktrees), and, while one is shown,
   * the bar that names it and leads back to the session.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/components/OpenOtherProject.svelte`.
   */
  import Cloud from '@lucide/svelte/icons/cloud';
  import FolderSearch from '@lucide/svelte/icons/folder-search';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Lock from '@lucide/svelte/icons/lock';
  import { onDestroy, untrack } from 'svelte';

  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore } from '@/entities/project';
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import type { WorktreeDto } from '@/shared/api';
  import { cn, createAbortScope } from '@/shared/lib';
  import { Button, buttonVariants } from '@/shared/ui/button';
  import * as Command from '@/shared/ui/command';
  import * as Popover from '@/shared/ui/popover';
  import {
    fetchWorktreesForProjects,
    startNewSessionInViewedFolder
  } from '../api/otherProjectPickerSocket';
  import {
    buildOtherProjectGroups,
    describeOtherProjectReadOnlyReason,
    findSessionWorkingInFolder,
    otherProjectMachineLabel,
    otherProjectMiddleTruncatePath,
    type OtherProjectOption
  } from '../model/otherProjectOptions';

  interface Props {
    onNewSessionHere?(projectId: string, folder: string, machine: string): void;
  }
  let { onNewSessionHere }: Props = $props();

  let open = $state(false);
  let actionError = $state<string | null>(null);
  let worktreesByProject = $state.raw<Record<string, readonly WorktreeDto[]>>({});
  const worktreeReads = createAbortScope();

  // Folder-override invalidation on session switch lives in WorkbenchScreen so it runs
  // even when this picker is unmounted; clear local banner errors when switching sessions.
  let previousSessionId = untrack(() => sessionSelectionStore.selectedId);
  $effect(() => {
    const currentId = sessionSelectionStore.selectedId;
    if (currentId !== previousSessionId) {
      previousSessionId = currentId;
      untrack(() => {
        actionError = null;
      });
    }
  });

  onDestroy(() => {
    worktreeReads.dispose();
  });

  const session = $derived(sessionSelectionStore.selected);
  const sessionMachine = $derived(session?.machine || 'local');
  const sessionRoot = $derived(
    (session?.checkoutRoot ?? session?.root ?? '').trim().replace(/\/+$/, '')
  );
  const folderOverride = $derived(sessionInspectedTargetStore.folderOverride);

  const groups = $derived(
    buildOtherProjectGroups(
      projectDirectoryStore.list,
      machineDirectoryStore.list,
      worktreesByProject
    )
  );

  const viewedOption = $derived.by(() => {
    if (!folderOverride) return null;
    const normalizedFolder = folderOverride.folder.trim().replace(/\/+$/, '');
    return (
      groups
        .flatMap((group) => group.options)
        .find(
          (option) =>
            option.machine === folderOverride.machine &&
            option.folder.trim().replace(/\/+$/, '') === normalizedFolder
        ) ?? null
    );
  });

  const viewedName = $derived(
    viewedOption?.label ??
      folderOverride?.folder.replace(/\/+$/, '').split('/').at(-1) ??
      ''
  );
  const viewedMachine = $derived(
    folderOverride
      ? otherProjectMachineLabel(folderOverride.machine, machineDirectoryStore.list)
      : ''
  );

  const workingSession = $derived(
    folderOverride
      ? findSessionWorkingInFolder(
          folderOverride.machine,
          folderOverride.folder,
          sessionDirectoryStore.list,
          sessionSelectionStore.selectedId
        )
      : null
  );
  const readOnlyReason = $derived(describeOtherProjectReadOnlyReason(workingSession));

  async function loadWorktrees(): Promise<void> {
    const signal = worktreeReads.next();
    const visibleProjects = projectDirectoryStore.list.filter((project) => !project.removedAt);
    const loaded = await fetchWorktreesForProjects(visibleProjects, signal);
    if (signal.aborted) return;
    worktreesByProject = loaded;
  }

  function pick(option: OtherProjectOption): void {
    open = false;
    actionError = null;
    const sameAsSession =
      option.machine === sessionMachine &&
      option.folder.trim().replace(/\/+$/, '') === sessionRoot;
    if (sameAsSession) {
      sessionInspectedTargetStore.clearFolderOverride();
      return;
    }
    sessionInspectedTargetStore.setFolderOverride({
      kind: 'folder-view',
      machine: option.machine,
      projectId: option.projectId,
      folder: option.folder
    });
  }

  function backToSession(): void {
    actionError = null;
    sessionInspectedTargetStore.clearFolderOverride();
  }

  async function handleNewSessionHere(option: OtherProjectOption): Promise<void> {
    actionError = null;
    if (onNewSessionHere) {
      onNewSessionHere(option.projectId, option.folder, option.machine);
      return;
    }
    try {
      await startNewSessionInViewedFolder(option.projectId, option.folder, option.machine);
    } catch (error) {
      actionError = error instanceof Error ? error.message : String(error);
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (open && event.key === 'Escape') {
      event.stopPropagation();
      open = false;
      worktreeReads.next();
    }
  }}
/>

<div
  class={cn(
    'mx-3 mt-1 mb-2 flex min-w-0 flex-none flex-col gap-1',
    folderOverride && 'rounded-lg bg-secondary p-1'
  )}
  data-testid="other-project-picker"
>
  <div class="flex min-w-0 items-center gap-1">
    <Popover.Root
      bind:open
      onOpenChange={(next) => {
        if (next) void loadWorktrees();
        else worktreeReads.next();
      }}
    >
      {#if open}
        <Popover.Portal>
          <div
            class="dismiss-backdrop"
            style="z-index: 249;"
            data-occludes-chat
            aria-hidden="true"
            onpointerdown={(event) => {
              event.stopPropagation();
              open = false;
              worktreeReads.next();
            }}
          ></div>
        </Popover.Portal>
      {/if}
      <Popover.Trigger
        class={cn(
          buttonVariants({ variant: 'ghost', size: 'sm' }),
          'min-w-0 shrink justify-start text-[13px]'
        )}
      >
        <FolderSearch class="size-[14px] text-muted-foreground" aria-hidden="true" />
        <span class="min-w-0 truncate">
          {folderOverride ? `Viewing ${viewedName} on ${viewedMachine}` : 'Open another project'}
        </span>
      </Popover.Trigger>
      <Popover.Content align="start" class="next-shell z-[250] w-[440px] max-w-[92vw] animate-none! gap-0 p-0">
        <Popover.Header class="px-3 pt-3 pb-2">
          <Popover.Title class="text-[13px] font-medium">Open another project</Popover.Title>
          <Popover.Description class="text-[13px] text-muted-foreground">
            Look at or edit another project's files without starting a session. Git is read-only
            while another session works there, so its checkout is never disturbed.
          </Popover.Description>
        </Popover.Header>
        <Command.Root class="rounded-none! border-t">
          <Command.Input placeholder="Filter projects" />
          <Command.List class="max-h-[400px]">
            <Command.Empty>No project matches.</Command.Empty>
            {#each groups as group (group.machine)}
              <Command.Group heading={group.label}>
                {#each group.options as option (option.path)}
                  <Command.Item
                    class="items-start"
                    value={`${group.label} ${option.label} ${option.path}`}
                    onSelect={() => pick(option)}
                  >
                    {#if !option.worktree}
                      {#if group.machine === 'local'}
                        <Laptop class="mt-0.5" />
                      {:else}
                        <Cloud class="mt-0.5" />
                      {/if}
                    {/if}
                    <span class={cn('flex min-w-0 flex-1 flex-col', option.worktree && 'pl-6')}>
                      <span class="text-[13px] break-words">{option.label}</span>
                      <span
                        class="truncate text-[13px] text-muted-foreground"
                        title={option.folder}
                      >
                        {otherProjectMiddleTruncatePath(option.detail, 46)}
                      </span>
                    </span>
                  </Command.Item>
                {/each}
              </Command.Group>
            {/each}
          </Command.List>
        </Command.Root>
      </Popover.Content>
    </Popover.Root>
  </div>
  {#if folderOverride && readOnlyReason}
    <p class="flex min-w-0 items-start gap-2 px-2.5 text-[13px] text-muted-foreground">
      <Lock class="mt-0.5 size-[14px] flex-none" aria-hidden="true" />
      <span class="min-w-0">{readOnlyReason}</span>
    </p>
  {/if}
  {#if actionError}
    <p class="px-2.5 text-[12px] text-[var(--color-bad)]">{actionError}</p>
  {/if}
  {#if folderOverride}
    <div class="flex min-w-0 flex-wrap items-center justify-end gap-1">
      {#if readOnlyReason && viewedOption}
        {@const here = viewedOption}
        <Button
          size="sm"
          variant="outline"
          class="text-[13px]"
          onclick={() => void handleNewSessionHere(here)}
        >
          New session here
        </Button>
      {/if}
      <Button size="sm" variant="ghost" class="text-[13px]" onclick={backToSession}>
        Back to session
      </Button>
    </div>
  {/if}
</div>

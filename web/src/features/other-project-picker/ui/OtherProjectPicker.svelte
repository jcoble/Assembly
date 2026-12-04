<script lang="ts">
  /**
   * The right panel's "Open another project" control: a compact single-row trigger (~34px idle),
   * a popover listing every project on this machine and each connected remote machine (with
   * non-prunable worktrees, Current/Agent here/Busy/Remote badges, and `+ New project…`), and a
   * pinned override card when inspecting another folder without stealing focus from agent drift.
   */
  import Check from '@lucide/svelte/icons/check';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import Cloud from '@lucide/svelte/icons/cloud';
  import FolderSearch from '@lucide/svelte/icons/folder-search';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Lock from '@lucide/svelte/icons/lock';
  import Plus from '@lucide/svelte/icons/plus';
  import { onDestroy, untrack } from 'svelte';

  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore, projectSetupRequestStore } from '@/entities/project';
  import {
    agentCwdStore,
    folderBasename,
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore,
    type AgentCwdChange
  } from '@/entities/session';
  import type { WorktreeDto } from '@/shared/api';
  import { cn, createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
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
    otherProjectShortPath,
    type OtherProjectOption
  } from '../model/otherProjectOptions';

  interface Props {
    onNewSessionHere?: (projectId: string, folder: string, machine: string) => void;
    activeAgentCwd?: AgentCwdChange | null;
    agentCwdDrifted?: boolean;
  }
  let {
    onNewSessionHere,
    activeAgentCwd = null,
    agentCwdDrifted = false
  }: Props = $props();

  let open = $state(false);
  let actionError = $state<string | null>(null);
  let worktreesByProject = $state.raw<Record<string, readonly WorktreeDto[]>>({});
  const worktreeReads = createAbortScope();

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
  const sessionCheckoutLabel = $derived(
    sessionRoot ? folderBasename(sessionRoot, 'session') : 'session'
  );
  const folderOverride = $derived(sessionInspectedTargetStore.folderOverride);

  const groups = $derived(
    buildOtherProjectGroups(
      projectDirectoryStore.list,
      machineDirectoryStore.list,
      worktreesByProject,
      {
        agentCwd: activeAgentCwd
          ? { machine: activeAgentCwd.machine, observedFolder: activeAgentCwd.observedFolder }
          : null,
        currentCheckout: sessionRoot
          ? { machine: sessionMachine, folder: sessionRoot }
          : null
      }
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
      folderBasename(folderOverride?.folder, '')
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

  const pinnedAgentLabel = $derived(
    agentCwdDrifted && activeAgentCwd?.observedFolder
      ? folderBasename(activeAgentCwd.observedFolder, '')
      : ''
  );

  function isOptionSelected(option: OtherProjectOption): boolean {
    if (!folderOverride) return false;
    return (
      option.machine === folderOverride.machine &&
      option.folder.trim().replace(/\/+$/, '') ===
        folderOverride.folder.trim().replace(/\/+$/, '')
    );
  }

  function isOptionBusy(option: OtherProjectOption): boolean {
    return (
      findSessionWorkingInFolder(
        option.machine,
        option.folder,
        sessionDirectoryStore.list,
        sessionSelectionStore.selectedId
      ) !== null
    );
  }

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
      if (session?.id) agentCwdStore.returnToSession(session.id);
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

  function handleOpenNewProject(): void {
    open = false;
    worktreeReads.next();
    projectSetupRequestStore.openSetup({ source: 'right-panel' });
  }

  function handleNewSessionHere(): void {
    if (!folderOverride) return;
    actionError = null;
    const projectId = viewedOption?.projectId ?? folderOverride.projectId;
    const folder = viewedOption?.folder ?? folderOverride.folder;
    const machine = viewedOption?.machine ?? folderOverride.machine;
    if (onNewSessionHere) {
      onNewSessionHere(projectId, folder, machine);
      return;
    }
    startNewSessionInViewedFolder(projectId, folder, machine);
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

<div class="flex min-w-0 flex-none flex-col gap-1.5" data-testid="other-project-picker">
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
          class="dismiss-backdrop z-[249]"
          data-occludes-chat=""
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
        'flex h-7 w-full min-w-0 items-center gap-1.5 rounded-md border border-border/70',
        'bg-secondary/45 px-2 text-left text-[12.5px] text-foreground transition-colors',
        'hover:bg-secondary/80 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50'
      )}
      data-testid="other-project-trigger"
    >
      <FolderSearch class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span class="min-w-0 flex-1 truncate">
        {folderOverride ? `${viewedName} · ${viewedMachine}` : 'Open another project'}
      </span>
      <ChevronDown class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
    </Popover.Trigger>

    <Popover.Content
      align="start"
      class="next-shell z-[250] w-[360px] max-w-[92vw] animate-none! gap-0 p-0"
      data-occludes-chat=""
    >
      <Command.Root class="rounded-lg!">
        <Command.Input placeholder="Filter projects & worktrees…" />
        <Command.List class="max-h-[360px]">
          <Command.Empty>
            <div class="flex flex-col items-center gap-2 py-4">
              <span class="text-[12.5px] text-muted-foreground">
                {groups.length === 0 ? 'No projects added yet.' : 'No project matches.'}
              </span>
              <Button
                size="xs"
                variant="secondary"
                class="gap-1 text-[12px]"
                data-testid="other-project-empty-new"
                onclick={handleOpenNewProject}
              >
                <Plus class="size-3" aria-hidden="true" />
                New project…
              </Button>
            </div>
          </Command.Empty>

          {#each groups as group (group.machine)}
            <Command.Group heading={group.label}>
              {#each group.options as option (option.path)}
                {@const busy = isOptionBusy(option)}
                {@const selected = isOptionSelected(option)}
                <Command.Item
                  class="items-start gap-2 py-1.5"
                  value={`${group.label} ${option.label} ${option.detail} ${option.path}`}
                  onSelect={() => pick(option)}
                >
                  {#if !option.worktree}
                    {#if group.isRemote}
                      <Cloud class="mt-0.5 size-3.5 shrink-0 text-muted-foreground" />
                    {:else}
                      <Laptop class="mt-0.5 size-3.5 shrink-0 text-muted-foreground" />
                    {/if}
                  {/if}
                  <span class={cn('flex min-w-0 flex-1 flex-col', option.worktree && 'pl-5')}>
                    <span class="flex min-w-0 items-center justify-between gap-1.5">
                      <span class="min-w-0 truncate text-[12.5px] font-medium">
                        {option.label}
                      </span>
                      <span class="flex shrink-0 items-center gap-1">
                        {#if option.agentHere}
                          <span
                            class="rounded-full bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_18%,transparent)] px-1.5 py-0.5 text-[10.5px] font-medium text-[var(--color-info,#60a5fa)]"
                            data-testid="other-project-agent-here"
                          >
                            Agent here
                          </span>
                        {/if}
                        {#if option.isCurrent}
                          <span
                            class="rounded-full bg-[color-mix(in_srgb,var(--color-accent)_16%,transparent)] px-1.5 py-0.5 text-[10.5px] font-medium text-[var(--color-accent)]"
                          >
                            Current
                          </span>
                        {/if}
                        {#if busy}
                          <span
                            class="inline-flex items-center gap-0.5 rounded-full bg-[color-mix(in_srgb,var(--color-attention)_18%,transparent)] px-1.5 py-0.5 text-[10.5px] font-medium text-[var(--color-attention)]"
                          >
                            <Lock class="size-2.5" aria-hidden="true" />
                            Busy
                          </span>
                        {/if}
                        {#if group.isRemote && !option.worktree}
                          <span
                            class="rounded-full bg-secondary px-1.5 py-0.5 text-[10.5px] text-muted-foreground"
                          >
                            Remote
                          </span>
                        {/if}
                        {#if selected}
                          <Check class="size-3.5 text-[var(--color-accent)]" aria-hidden="true" />
                        {/if}
                      </span>
                    </span>
                    <span
                      class="truncate text-[11.5px] text-muted-foreground"
                      title={option.folder}
                    >
                      {otherProjectMiddleTruncatePath(option.detail, 44)}
                    </span>
                  </span>
                </Command.Item>
              {/each}
            </Command.Group>
          {/each}
        </Command.List>

        <div class="flex items-center justify-between border-t border-border/70 px-2 py-1.5">
          <button
            type="button"
            class="inline-flex items-center gap-1.5 rounded px-1.5 py-1 text-[12px] font-medium text-muted-foreground transition-colors hover:bg-secondary hover:text-foreground"
            data-testid="other-project-add-new"
            onclick={handleOpenNewProject}
          >
            <Plus class="size-3.5" aria-hidden="true" />
            New project…
          </button>
        </div>
      </Command.Root>
    </Popover.Content>
  </Popover.Root>

  {#if folderOverride}
    <div
      class="flex min-w-0 flex-col gap-1.5 rounded-lg border border-border/70 bg-secondary/50 p-2"
      data-testid="other-project-pinned-card"
    >
      <div class="flex min-w-0 items-start justify-between gap-2">
        <div class="flex min-w-0 flex-col">
          <span class="truncate text-[12.5px] font-semibold text-foreground">
            Viewing {viewedName}
          </span>
          <span
            class="truncate text-[11.5px] text-muted-foreground"
            title={folderOverride.folder}
          >
            {viewedMachine} · {otherProjectMiddleTruncatePath(
              otherProjectShortPath(folderOverride.folder),
              30
            )}
          </span>
        </div>
        <Button
          size="xs"
          variant="secondary"
          class="h-6 shrink-0 px-2 text-[11.5px]"
          data-testid="other-project-return-session"
          onclick={backToSession}
        >
          Return to {sessionCheckoutLabel}
        </Button>
      </div>

      {#if readOnlyReason}
        <div
          class="flex min-w-0 items-center gap-1.5 rounded-md border border-[color-mix(in_srgb,var(--color-attention)_35%,transparent)] bg-[color-mix(in_srgb,var(--color-attention)_12%,transparent)] px-2 py-1 text-[11.5px] text-[var(--color-attention)]"
          data-testid="other-project-readonly-reason"
        >
          <Lock class="size-3 shrink-0" aria-hidden="true" />
          <span class="min-w-0 truncate">{readOnlyReason}</span>
        </div>
      {/if}

      {#if actionError}
        <p class="m-0 text-[11.5px] text-[var(--color-bad)]">{actionError}</p>
      {/if}

      <div class="flex min-w-0 items-center justify-between gap-2">
        {#if pinnedAgentLabel}
          <span
            class="inline-flex min-w-0 items-center gap-1.5 truncate text-[11.5px] text-[var(--color-info,#60a5fa)]"
            title={`Agent is active in ${activeAgentCwd?.observedFolder ?? pinnedAgentLabel}`}
            data-testid="other-project-pinned-agent-pill"
          >
            <span class="size-1.5 shrink-0 rounded-full bg-[var(--color-info,#60a5fa)]"></span>
            <span class="truncate">Agent active in {pinnedAgentLabel}</span>
          </span>
        {:else}
          <span></span>
        {/if}

        <Button
          size="xs"
          variant="default"
          class="h-6 shrink-0 px-2 text-[11.5px]"
          data-testid="other-project-new-session"
          onclick={handleNewSessionHere}
        >
          New session
        </Button>
      </div>
    </div>
  {/if}
</div>

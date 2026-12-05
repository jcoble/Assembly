<!--
  ProjectsScreen.svelte — every project on the left, every machine on the right.
  Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/projects/ProjectsScreen.svelte.

  Opened from the home button, over the whole frame; the shell under it stays
  as it was, so Back returns to it. Choosing a machine narrows the list to that
  machine and makes it the one New project and Add folder start on. Clicking a
  project selects it; its ▶ button opens a new session there. In a narrow
  window the two panes become tabs. Each project's ⋯ menu renames it, changes its folder on the same
  machine, pins it to the top, or removes it (its files always stay). Each
  machine's ⋯ menu connects or disconnects it, makes a new project or adds a folder on it, or opens Manage.
-->
<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import FolderPlus from '@lucide/svelte/icons/folder-plus';
  import Pin from '@lucide/svelte/icons/pin';
  import Play from '@lucide/svelte/icons/play';
  import Plus from '@lucide/svelte/icons/plus';
  import X from '@lucide/svelte/icons/x';
  import { untrack } from 'svelte';

  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore, type ProjectRecord } from '@/entities/project';
  import { providerOpsStore } from '@/entities/provider';
  import { connectMachine, disconnectMachine, isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import * as Dialog from '@/shared/ui/dialog';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { Input } from '@/shared/ui/input';
  import { ListRow } from '@/shared/ui/list-row';
  import * as Tabs from '@/shared/ui/tabs';
  import {
    changeRegisteredProjectRoot,
    removeRegisteredProject,
    removeRegisteredProjectWithSessions,
    renameRegisteredProject,
    toggleRegisteredProjectPin
  } from '../api/projectsPageSocket';
  import {
    filterProjects,
    projectCountsByMachine,
    projectLastUsedLabel,
    projectMachineLabel,
    shortProjectPath,
    visibleProjects,
    type ProjectMachineProfile
  } from '../model/projects';
  import NewProjectDialog from './NewProjectDialog.svelte';
  import ProjectsFolderPickerDialog from './ProjectsFolderPickerDialog.svelte';
  import ProjectsMachinesPane from './ProjectsMachinesPane.svelte';
  import ProjectsMachinesPlaceholder from './ProjectsMachinesPlaceholder.svelte';

  interface Props {
    onBack: () => void;
    onOpenProject: (projectId: string) => void;
  }

  let { onBack, onOpenProject }: Props = $props();

  let machine = $state<string | null>(null);
  let selectedProjectId = $state<string | null>(null);
  let query = $state('');
  let addProjectOpen = $state(false);
  let newProjectOpen = $state(false);
  let machinesOpen = $state(false);
  let width = $state(0);
  let machinesError = $state('');
  let searchField = $state<HTMLInputElement | null>(null);
  let actionError = $state('');
  let renaming = $state<ProjectRecord | null>(null);
  let newName = $state('');
  let moving = $state<ProjectRecord | null>(null);
  let removing = $state<ProjectRecord | null>(null);
  let openMenuKey = $state<string | null>(null);

  /** Last used is read against the time the screen opened; it is open briefly. */
  const now = new Date();
  /** Ends a mutation or a connect still running when the screen closes. */
  const actionScope = createAbortScope();

  const remoteProfiles = $derived<ProjectMachineProfile[]>(
    machineDirectoryStore.list
      .filter(
        (entry) =>
          !entry.local &&
          entry.kind !== 'local' &&
          entry.name.trim() !== '' &&
          entry.name !== 'local'
      )
      .map((entry) => ({
        id: entry.name,
        name: entry.name,
        sshTarget: entry.ssh ?? null,
        connected: isMachineConnected(entry)
      }))
  );

  const projects = $derived(
    visibleProjects(
      projectDirectoryStore.list,
      remoteProfiles.map((profile) => profile.id)
    )
  );
  const rows = $derived(filterProjects(projects, machine, query));
  const counts = $derived(projectCountsByMachine(projects));
  const machines = $derived([
    { id: 'local', name: providerOpsStore.localMachineLabel, connected: true },
    ...remoteProfiles.map((profile) => ({
      id: profile.id,
      name: profile.name,
      connected: profile.connected
    }))
  ]);
  /** The window can't be narrower than 900px, so this catches the narrowest ones. */
  const narrow = $derived(width > 0 && width < 960);

  const hasChildOverlay = $derived(
    addProjectOpen ||
      newProjectOpen ||
      moving !== null ||
      renaming !== null ||
      removing !== null ||
      machinesOpen ||
      openMenuKey !== null
  );

  $effect(() =>
    untrack(() => {
      searchField?.focus();
      const releaseProjects = projectDirectoryStore.acquire();
      void projectDirectoryStore.reload();
      return () => {
        actionScope.dispose();
        releaseProjects();
      };
    })
  );

  /** Connects or disconnects a saved machine via `.NET` `machines/connect` or `machines/disconnect`. */
  async function toggleConnection(id: string, connected: boolean): Promise<void> {
    machinesError = '';
    const signal = actionScope.next();
    try {
      if (connected) {
        await disconnectMachine(id, { signal });
      } else {
        await connectMachine(id, { signal });
      }
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      machinesError = presentError(error).summary;
    }
  }

  /** Waits for one project change, then reads the list again; a refusal is shown on the screen. */
  async function applyProjectChange(run: (signal: AbortSignal) => Promise<void>): Promise<boolean> {
    actionError = '';
    const signal = actionScope.next();
    try {
      await run(signal);
      if (signal.aborted) return false;
      return true;
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return false;
      actionError = presentError(error).summary;
      return false;
    }
  }

  async function rename(): Promise<void> {
    const project = renaming;
    if (!project) return;
    const ok = await applyProjectChange((signal) =>
      renameRegisteredProject(project.id, newName, signal)
    );
    if (!ok) return;
    renaming = null;
  }

  /** A refusal belongs to the rename it answered, so it goes when the dialog does. */
  function closeRename(): void {
    renaming = null;
    actionError = '';
  }

  /** The folder picker shows a refusal itself, so this one lets it through. */
  async function changeFolder(path: string): Promise<void> {
    if (!moving) return;
    const signal = actionScope.next();
    await changeRegisteredProjectRoot(moving.id, path, signal);
  }

  async function remove(deleteSessions: boolean): Promise<void> {
    const project = removing;
    removing = null;
    if (!project) return;
    await applyProjectChange(async (signal) => {
      if (deleteSessions) {
        await removeRegisteredProjectWithSessions(project.id, signal);
      } else {
        await removeRegisteredProject(project.id, signal);
      }
    });
  }

  function handleMenuOpenChange(key: string, next: boolean): void {
    if (next) openMenuKey = key;
    else if (openMenuKey === key) openMenuKey = null;
  }
</script>

{#snippet projectsPane()}
  <section class="pane" aria-label="Projects">
    <div class="flex items-center gap-2">
      <h2 class="pane-title">Projects</h2>
      <Input
        class="ml-auto h-8 max-w-64"
        placeholder="Search projects…"
        aria-label="Search projects"
        bind:value={query}
        bind:ref={searchField}
      />
    </div>
    <div class="flex items-center gap-2">
      {#if machine}
        <Chip data-testid="projects-machine-filter">
          Showing: {projectMachineLabel(machine, remoteProfiles)}
          <button
            type="button"
            class="chip-clear"
            aria-label="Show every machine"
            onclick={() => (machine = null)}
          >
            <X />
          </button>
        </Chip>
      {/if}
      <Button class="ml-auto" size="sm" onclick={() => (newProjectOpen = true)}>
        <Plus />New project
      </Button>
      <Button variant="ghost" size="sm" onclick={() => (addProjectOpen = true)}>
        <FolderPlus />Add folder
      </Button>
    </div>
    {#if actionError || projectDirectoryStore.error || machinesError || machineDirectoryStore.error}
      <p class="text-[13px] text-destructive" data-testid="projects-error">
        {actionError || projectDirectoryStore.error || machinesError || machineDirectoryStore.error}
      </p>
    {/if}
    <div class="pane-list">
      {#if projects.length === 0}
        <EmptyState title="No projects yet." body="A project is a folder Assembly works in.">
          {#snippet actions()}
            <Button size="sm" onclick={() => (newProjectOpen = true)}>New project</Button>
            <Button variant="ghost" size="sm" onclick={() => (addProjectOpen = true)}>
              Add existing folder
            </Button>
          {/snippet}
        </EmptyState>
      {:else if rows.length === 0}
        <p class="px-2 py-4 text-[13px] text-muted-foreground">No projects match.</p>
      {:else}
        {#each rows as project (project.id)}
          {@const menuKey = `project:${project.id}`}
          <ListRow
            data-testid="projects-row"
            actionsLabel="Project actions"
            selected={selectedProjectId === project.id}
            onclick={() => (selectedProjectId = project.id)}
          >
            {#if project.pinnedAt != null}
              <Pin class="size-3.5 shrink-0 text-muted-foreground" aria-label="Pinned" />
            {/if}
            <span class="max-w-[14rem] shrink-0 truncate font-medium">{project.title}</span>
            <Chip class="shrink-0">{projectMachineLabel(project.machine, remoteProfiles)}</Chip>
            <span class="min-w-0 flex-1 truncate text-right text-sm text-muted-foreground" title={project.rootPath}>
              {shortProjectPath(project.rootPath)}
            </span>
            <!-- The right margin keeps the ▶ and ⋯ buttons clear of the label. -->
            <span class="mr-16 w-8 shrink-0 text-right text-sm text-muted-foreground">
              {projectLastUsedLabel(project.lastUsedAt, now)}
            </span>
            {#snippet actions()}
              <Button
                variant="ghost"
                size="icon-sm"
                aria-label={`New session in ${project.title}`}
                onclick={() => onOpenProject(project.id)}
              >
                <Play />
              </Button>
              <DropdownMenu.Root
                open={openMenuKey === menuKey}
                onOpenChange={(next) => handleMenuOpenChange(menuKey, next)}
              >
                <DropdownMenu.Trigger>
                  {#snippet child({ props })}
                    <Button
                      {...props}
                      variant="ghost"
                      size="icon-sm"
                      aria-label={`Actions for ${project.title}`}
                    >
                      <Ellipsis />
                    </Button>
                  {/snippet}
                </DropdownMenu.Trigger>
                <DropdownMenu.Content class="w-44" align="end">
                  <DropdownMenu.Item
                    onSelect={() => {
                      actionError = '';
                      newName = project.title;
                      renaming = project;
                    }}
                  >
                    Rename…
                  </DropdownMenu.Item>
                  <DropdownMenu.Item onSelect={() => (moving = project)}>
                    Change folder…
                  </DropdownMenu.Item>
                  <DropdownMenu.Item
                    onSelect={() =>
                      void applyProjectChange((signal) =>
                        toggleRegisteredProjectPin(project.id, project.pinnedAt == null, signal)
                      )}
                  >
                    {project.pinnedAt == null ? 'Pin' : 'Unpin'}
                  </DropdownMenu.Item>
                  <DropdownMenu.Separator />
                  <DropdownMenu.Item variant="destructive" onSelect={() => (removing = project)}>
                    Remove…
                  </DropdownMenu.Item>
                </DropdownMenu.Content>
              </DropdownMenu.Root>
            {/snippet}
          </ListRow>
        {/each}
      {/if}
    </div>
  </section>
{/snippet}

{#snippet machinesPane()}
  <ProjectsMachinesPane
    {machines}
    selectedMachine={machine}
    {counts}
    {openMenuKey}
    onSelectMachine={(id) => (machine = machine === id ? null : id)}
    onMenuOpenChange={handleMenuOpenChange}
    onToggleConnection={(id, connected) => void toggleConnection(id, connected)}
    onNewProjectHere={(id) => {
      machine = id;
      newProjectOpen = true;
    }}
    onAddFolderHere={(id) => {
      machine = id;
      addProjectOpen = true;
    }}
    onManageMachines={() => (machinesOpen = true)}
  />
{/snippet}

{#if openMenuKey !== null}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      openMenuKey = null;
    }}
  ></div>
{/if}

<!-- Escape closes the screen regardless of focus, letting dialogs and menus handle it first. -->
<svelte:window
  onkeydown={(event) => {
    if (event.key !== 'Escape' || event.defaultPrevented || hasChildOverlay) return;
    event.preventDefault();
    onBack();
  }}
/>

<div
  class="projects-screen"
  role="region"
  aria-label="Projects"
  bind:clientWidth={width}
  data-testid="projects-screen"
>
  <header class="flex items-center gap-2">
    <Button variant="ghost" size="sm" onclick={onBack}><ArrowLeft />Back</Button>
  </header>
  {#if narrow}
    <Tabs.Root value="projects" class="min-h-0 flex-1">
      <Tabs.List>
        <Tabs.Trigger value="projects">Projects</Tabs.Trigger>
        <Tabs.Trigger value="machines">Machines</Tabs.Trigger>
      </Tabs.List>
      <Tabs.Content value="projects" class="min-h-0 data-[state=active]:flex">
        {@render projectsPane()}
      </Tabs.Content>
      <Tabs.Content value="machines" class="min-h-0 data-[state=active]:flex">
        {@render machinesPane()}
      </Tabs.Content>
    </Tabs.Root>
  {:else}
    <div class="panes">
      {@render projectsPane()}
      {@render machinesPane()}
    </div>
  {/if}
</div>

{#if addProjectOpen}
  <ProjectsFolderPickerDialog
    profiles={remoteProfiles}
    {machine}
    onAdded={() => (addProjectOpen = false)}
    onAddRemote={() => (machinesOpen = true)}
    onManageRemotes={() => (machinesOpen = true)}
    onClose={() => (addProjectOpen = false)}
  />
{/if}

{#if newProjectOpen}
  <NewProjectDialog
    profiles={remoteProfiles}
    {machine}
    onCreated={() => (newProjectOpen = false)}
    onClose={() => (newProjectOpen = false)}
  />
{/if}

{#if moving}
  <ProjectsFolderPickerDialog
    profiles={remoteProfiles}
    machine={moving.machine}
    chooseFolder={changeFolder}
    onAdded={() => (moving = null)}
    onAddRemote={() => (machinesOpen = true)}
    onManageRemotes={() => (machinesOpen = true)}
    onClose={() => (moving = null)}
  />
{/if}

<Dialog.Root
  open={renaming !== null}
  onOpenChange={(next) => {
    if (!next) closeRename();
  }}
>
  <Dialog.Content class="sm:max-w-[420px]">
    <Dialog.Header>
      <Dialog.Title>Rename project</Dialog.Title>
      <Dialog.Description>Only the name changes. The folder stays where it is.</Dialog.Description>
    </Dialog.Header>
    <form
      class="flex min-w-0 flex-col gap-3"
      onsubmit={(event) => {
        event.preventDefault();
        void rename();
      }}
    >
      <Input aria-label="Project name" bind:value={newName} />
      {#if actionError}<p class="text-[13px] text-destructive">{actionError}</p>{/if}
      <Dialog.Footer>
        <Button type="button" variant="ghost" size="sm" onclick={closeRename}>Cancel</Button>
        <Button type="submit" size="sm">Rename</Button>
      </Dialog.Footer>
    </form>
  </Dialog.Content>
</Dialog.Root>

<AlertDialog.Root
  open={removing !== null}
  onOpenChange={(next) => {
    if (!next) removing = null;
  }}
>
  <AlertDialog.Content
    class="data-[size=default]:sm:max-w-md"
    interactOutsideBehavior="close"
    escapeKeydownBehavior="close"
  >
    <AlertDialog.Header>
      <AlertDialog.Title>Remove {removing?.title}?</AlertDialog.Title>
      <AlertDialog.Description>
        It leaves the project list. Its files stay where they are. Choose what happens to its
        sessions.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer class="bg-transparent">
      <AlertDialog.Cancel size="sm">Cancel</AlertDialog.Cancel>
      <AlertDialog.Action size="sm" variant="destructive" onclick={() => void remove(true)}>
        Delete its sessions too
      </AlertDialog.Action>
      <AlertDialog.Action size="sm" onclick={() => void remove(false)}>
        Keep its sessions
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<Dialog.Root bind:open={machinesOpen}>
  <Dialog.Content class="max-h-[85vh] overflow-y-auto p-0 sm:max-w-[520px]">
    <Dialog.Title class="sr-only">Machines</Dialog.Title>
    {#if machinesOpen}
      <ProjectsMachinesPlaceholder
        profiles={remoteProfiles}
        onClose={() => (machinesOpen = false)}
      />
    {/if}
  </Dialog.Content>
</Dialog.Root>

<style>
  .projects-screen {
    position: absolute;
    inset: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    gap: var(--space-3);
    padding: var(--space-3) var(--space-5) var(--space-5);
    background: var(--color-bg);
  }

  .panes {
    display: grid;
    flex: 1 1 auto;
    grid-template-columns: minmax(0, 1fr) minmax(260px, 320px);
    gap: var(--space-4);
    min-height: 0;
  }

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

  .chip-clear {
    display: grid;
    place-items: center;
    margin-right: -4px;
    border-radius: 50%;
  }

  .chip-clear :global(svg) {
    width: 12px;
    height: 12px;
  }

  .chip-clear:hover {
    color: var(--color-text);
  }
</style>

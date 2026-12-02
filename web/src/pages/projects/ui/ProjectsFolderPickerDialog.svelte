<!--
  ProjectsFolderPickerDialog.svelte — "Add folder" / "Change folder" dialog.
  Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/projects/AddProjectDialog.svelte,
  wired to `.NET` `projects/folders`, `folders/inspect`, `projects/add`, and `git/start` (`createProject`).

  Two steps in one command dialog: choose the machine, then browse its folders
  and add one. The folder is checked on the machine that owns it; a refusal
  (git's own folder, a folder inside a repository, a missing path) is shown
  under the path field, and Add checks again when pressed again. A path that
  names a new folder in the listed one is created there first (no `git init`);
  otherwise nothing here writes to the folder. With `chooseFolder` it picks a
  new folder for an existing project on the same machine instead of adding one.
-->
<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import CircleAlert from '@lucide/svelte/icons/circle-alert';
  import Cloud from '@lucide/svelte/icons/cloud';
  import CornerLeftUp from '@lucide/svelte/icons/corner-left-up';
  import Folder from '@lucide/svelte/icons/folder';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Plus from '@lucide/svelte/icons/plus';
  import Settings2 from '@lucide/svelte/icons/settings-2';
  import { untrack } from 'svelte';

  import type { ProjectRecord } from '@/entities/project';
  import { providerOpsStore } from '@/entities/provider';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Command from '@/shared/ui/command';
  import { Input } from '@/shared/ui/input';
  import {
    checkProjectFolderExists,
    listProjectFolders,
    pickNativeProjectFolder,
    registerExistingProject,
    startCreateProjectOperation,
    type CreateProjectOperationHandle
  } from '../api/projectsPageSocket';
  import {
    createProjectFolderBrowser,
    type ProjectFolderCheck,
    type ProjectFolderListing
  } from '../model/projectFolderBrowser';
  import {
    folderChildEntry,
    isNewFolderPath,
    projectMachineLabel,
    splitNewFolderPath,
    type ProjectMachineProfile
  } from '../model/projects';

  interface Props {
    profiles: ProjectMachineProfile[];
    /** Start on this machine's folders instead of asking for a machine. */
    machine?: string | null;
    onAdded: (project: ProjectRecord) => void;
    onAddRemote: () => void;
    onManageRemotes: () => void;
    onClose: () => void;
    /** Hands the chosen folder here instead of adding a project; the dialog stays on `machine`. */
    chooseFolder?: (path: string) => Promise<void>;
  }

  let {
    profiles,
    machine: startMachine = null,
    onAdded,
    onAddRemote,
    onManageRemotes,
    onClose,
    chooseFolder
  }: Props = $props();

  const isMac = typeof navigator !== 'undefined' && /Mac/i.test(navigator.platform);

  const browser = createProjectFolderBrowser({
    listFolders: listProjectFolders,
    checkFolderExists: checkProjectFolderExists,
    createScope: createAbortScope,
    isAbort: isSocketAbort
  });
  const submitScope = createAbortScope();
  let createOperation: CreateProjectOperationHandle | null = null;

  let open = $state(true);
  // The starting machine is read once: the dialog is mounted per use.
  // svelte-ignore state_referenced_locally
  let step = $state<'machine' | 'folder'>(startMachine ? 'folder' : 'machine');
  let search = $state('');
  // svelte-ignore state_referenced_locally
  let machine = $state(startMachine ?? 'local');
  let path = $state('');
  let listing = $state<ProjectFolderListing | null>(null);
  let message = $state('');
  let adding = $state(false);
  let pathField = $state<HTMLInputElement | null>(null);
  let homePath = $state('');
  let checkedFolder = $state<ProjectFolderCheck | null>(null);

  const machineLabel = $derived(projectMachineLabel(machine, profiles));
  const pathChecked = $derived(checkedFolder?.path === path.trim() && checkedFolder?.machine === machine);
  const canAdd = $derived(Boolean(path.trim()) && !adding && (Boolean(chooseFolder) || pathChecked));
  /** The path names a folder that is not there yet: Enter and the button create it. Choosing a folder creates none. */
  const newFolder = $derived(
    !chooseFolder && pathChecked && isNewFolderPath(resolveTilde(path), listing, checkedFolder!.exists)
  );
  const directoryEntries = $derived(
    listing ? listing.directories.map((entry) => folderChildEntry(listing!.path, entry)) : []
  );

  function resolveTilde(raw: string): string {
    const requested = raw.trim();
    if (!homePath) return requested;
    if (requested === '~') return homePath;
    if (requested.startsWith('~/')) return `${homePath}/${requested.slice(2)}`;
    return requested;
  }

  $effect(() =>
    untrack(() => {
      if (step === 'folder') void startOnFolder();
      return () => {
        createOperation?.cancel();
        createOperation = null;
        browser.dispose();
        submitScope.dispose();
      };
    })
  );

  $effect(() => {
    const requested = path.trim();
    const owner = machine;
    const home = homePath;
    checkedFolder = null;
    if (requested && !chooseFolder && (!requested.startsWith('~') || home)) {
      const resolved =
        requested === '~' ? home : requested.startsWith('~/') ? `${home}/${requested.slice(2)}` : requested;
      void runCheckFolder(owner, requested, resolved);
    } else {
      browser.cancelCheck();
    }
  });

  // The folder step opens with the path field focused so typing goes there.
  $effect(() => {
    if (step === 'folder') pathField?.focus();
  });

  async function runCheckFolder(owner: string, requested: string, resolved: string): Promise<void> {
    const outcome = await browser.check(owner, requested, resolved);
    if (outcome.status === 'aborted') return;
    if (outcome.status === 'ok') {
      checkedFolder = outcome.result;
      message = '';
    } else {
      checkedFolder = null;
      message = outcome.message;
    }
  }

  /** Opened on a machine: list its home, then take focus back from the dialog's own first-focus. */
  async function startOnFolder(): Promise<void> {
    await list('~');
    pathField?.focus();
  }

  function close(): void {
    createOperation?.cancel();
    createOperation = null;
    browser.dispose();
    submitScope.dispose();
    open = false;
    onClose();
  }

  function withSlash(folder: string): string {
    return folder.endsWith('/') ? folder : `${folder}/`;
  }

  function parentOf(folder: string): string {
    const trimmed = folder.replace(/\/+$/, '');
    const parent = trimmed.slice(0, trimmed.lastIndexOf('/'));
    return withSlash(parent || '/');
  }

  async function list(folder: string): Promise<void> {
    const outcome = await browser.list(machine, folder);
    if (outcome.status === 'aborted') return;
    if (outcome.status === 'ok') {
      listing = outcome.listing;
      if (folder === '~') homePath = outcome.listing.path;
      if (folder === '~' && !path) path = withSlash(outcome.listing.path);
      message = '';
    } else {
      listing = null;
      message = outcome.message;
    }
  }

  function chooseMachine(id: string): void {
    machine = id;
    step = 'folder';
    search = '';
    path = '';
    listing = null;
    homePath = '';
    message = '';
    void list('~');
  }

  function openFolder(folder: string): void {
    path = withSlash(folder);
    void list(path);
  }

  async function add(): Promise<void> {
    if (!canAdd) return;
    adding = true;
    message = '';
    const requested = resolveTilde(path);
    const signal = submitScope.next();
    try {
      if (chooseFolder) {
        await chooseFolder(requested);
        if (signal.aborted) return;
        close();
        return;
      }
      if (newFolder) {
        const parts = splitNewFolderPath(requested);
        if (!parts) {
          message = 'Choose a valid folder name.';
          adding = false;
          return;
        }
        createOperation?.cancel();
        createOperation = startCreateProjectOperation(
          {
            machine,
            parentPath: parts.parentPath,
            name: parts.name,
            kind: 'empty',
            source: null
          },
          {
            onSucceeded: (project) => {
              createOperation = null;
              adding = false;
              open = false;
              onAdded(project);
            },
            onFailed: (errMsg) => {
              createOperation = null;
              adding = false;
              message = errMsg;
            }
          }
        );
        return;
      }
      const project = await registerExistingProject(machine, requested, signal);
      if (signal.aborted) return;
      open = false;
      onAdded(project);
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      message = presentError(error).summary;
    } finally {
      if (!createOperation) adding = false;
    }
  }

  async function openInFinder(): Promise<void> {
    const signal = submitScope.next();
    try {
      const picked = await pickNativeProjectFolder(resolveTilde(path) || null, signal);
      if (signal.aborted) return;
      if (picked.path) openFolder(picked.path);
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      message = presentError(error).summary;
    }
  }

  function machineKeydown(event: KeyboardEvent): void {
    if (event.key === 'Backspace' && !search) {
      event.preventDefault();
      close();
    }
  }

  function pathKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey || newFolder)) {
      event.preventDefault();
      event.stopPropagation();
      void add();
    } else if (event.key === 'Backspace' && path.endsWith('/') && path !== '/') {
      event.preventDefault();
      openFolder(parentOf(path));
    }
  }

  function pathInput(): void {
    if (path.endsWith('/') && !newFolder) void list(path);
  }
</script>

<Command.Dialog
  bind:open
  onOpenChange={(next) => {
    if (!next) close();
  }}
  shouldFilter={step === 'machine'}
  title={chooseFolder ? 'Change folder' : 'Add a project'}
  description="Choose a machine, then a folder on it."
  class="top-[17%] sm:max-w-[576px]"
>
  {#if step === 'machine'}
    <div class="flex items-center gap-1 border-b pl-2">
      <!-- Out of the tab order so the dialog opens with focus in the search field. -->
      <Button variant="ghost" size="icon-sm" aria-label="Close" tabindex={-1} onclick={close}>
        <ArrowLeft />
      </Button>
      <div class="min-w-0 flex-1 [&_[data-slot=command-input-wrapper]]:border-0">
        <Command.Input placeholder="Search machines…" bind:value={search} onkeydown={machineKeydown} />
      </div>
    </div>
    <Command.List class="max-h-[360px]">
      <Command.Empty>No machine matches.</Command.Empty>
      <Command.Group heading="Add a project on">
        <Command.Item value={providerOpsStore.localMachineLabel} onSelect={() => chooseMachine('local')}>
          <Laptop />
          <span class="text-[13px]">{providerOpsStore.localMachineLabel}</span>
        </Command.Item>
        {#each profiles as profile (profile.id)}
          <Command.Item
            value={`${profile.name} ${profile.sshTarget ?? ''}`}
            onSelect={() => chooseMachine(profile.id)}
          >
            <Cloud />
            <span class="flex min-w-0 flex-col">
              <span class="truncate text-[13px]">{profile.name}</span>
              {#if profile.sshTarget}
                <span class="truncate text-sm text-muted-foreground">{profile.sshTarget}</span>
              {/if}
            </span>
          </Command.Item>
        {/each}
      </Command.Group>
      <Command.Separator />
      <Command.Group>
        <Command.Item
          value="Add remote machine"
          onSelect={() => {
            close();
            onAddRemote();
          }}
        >
          <Plus />
          <span class="text-[13px]">Add remote machine…</span>
        </Command.Item>
        {#if profiles.length > 0}
          <Command.Item
            value="Manage remote machines"
            onSelect={() => {
              close();
              onManageRemotes();
            }}
          >
            <Settings2 />
            <span class="text-[13px]">Manage remote machines…</span>
          </Command.Item>
        {/if}
      </Command.Group>
    </Command.List>
  {:else}
    <div class="flex items-center gap-1 border-b py-1 pr-2 pl-2">
      {#if !chooseFolder}
        <Button
          variant="ghost"
          size="icon-sm"
          aria-label="Back to machines"
          onclick={() => {
            step = 'machine';
            message = '';
          }}
        >
          <ArrowLeft />
        </Button>
      {/if}
      <Input
        aria-label="Folder path"
        bind:ref={pathField}
        class="h-8 flex-1 border-0 bg-transparent text-[13px] shadow-none"
        bind:value={path}
        oninput={pathInput}
        onkeydown={pathKeydown}
      />
      {#if machine === 'local'}
        <Button variant="ghost" size="sm" onclick={() => void openInFinder()}>Open in Finder</Button>
      {/if}
      <Button size="sm" disabled={!canAdd} onclick={() => void add()}>
        {chooseFolder ? 'Choose' : newFolder ? 'Create' : 'Add'}
        <span class="opacity-70">{isMac ? '⌘' : 'Ctrl'} Enter</span>
      </Button>
    </div>
    {#if message}
      <p
        class="flex items-center gap-2 border-b px-3 py-2 text-[13px] text-destructive"
        data-testid="add-project-error"
      >
        <CircleAlert class="size-4 shrink-0" />{message}
      </p>
    {/if}
    <Command.List class="max-h-[360px]">
      <Command.Group heading={`Folders on ${machineLabel}`}>
        {#if listing}
          <Command.Item value=".." onSelect={() => openFolder(parentOf(listing!.path))}>
            <CornerLeftUp />
            <span class="text-[13px]">..</span>
          </Command.Item>
          {#each directoryEntries as entry (entry.fullPath)}
            <Command.Item value={entry.name} onSelect={() => openFolder(entry.fullPath)}>
              <Folder />
              <span class="truncate text-[13px]">{entry.name}</span>
            </Command.Item>
          {/each}
        {/if}
      </Command.Group>
    </Command.List>
  {/if}
  <div class="flex items-center gap-3 border-t px-3 py-2 text-sm text-muted-foreground">
    <span><kbd class="add-project-key">↑</kbd> <kbd class="add-project-key">↓</kbd> Navigate</span>
    <span
      ><kbd class="add-project-key">Enter</kbd>
      {step === 'machine' ? 'Select' : newFolder ? 'Create folder and add' : 'Open'}</span
    >
    <span><kbd class="add-project-key">Backspace</kbd> Back</span>
    <span><kbd class="add-project-key">Esc</kbd> Close</span>
  </div>
</Command.Dialog>

<style>
  .add-project-key {
    padding: 1px 5px;
    border-radius: 4px;
    background: var(--color-surface-raised);
    color: var(--color-text-2);
    font: inherit;
  }
</style>

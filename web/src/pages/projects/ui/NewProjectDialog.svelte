<!--
  NewProjectDialog.svelte — "New project" on the Projects screen.
  Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/projects/NewProjectDialog.svelte,
  wired to `.NET` `projects/recentParent` and `git/start` (`action: "createProject"`).

  Makes a new folder on a machine and adds it as a project: empty, empty with
  `git init`, or a `git clone` of a URL or path. The name goes in the "Put it
  in" folder, which starts as the parent of the machine's most recently used
  project and is changed with the Add folder picker. While the folder is being
  made only Cancel closes the dialog.
-->
<script lang="ts">
  import { untrack } from 'svelte';

  import { projectDirectoryStore, type ProjectRecord } from '@/entities/project';
  import { providerOpsStore } from '@/entities/provider';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { Input } from '@/shared/ui/input';
  import { Label } from '@/shared/ui/label';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import * as Select from '@/shared/ui/select';
  import {
    readRecentProjectParent,
    startCreateProjectOperation,
    type CreateProjectOperationHandle,
    type ProjectCreateKind
  } from '../api/projectsPageSocket';
  import { projectMachineLabel, type ProjectMachineProfile } from '../model/projects';
  import ProjectsFolderPickerDialog from './ProjectsFolderPickerDialog.svelte';

  interface Props {
    profiles: ProjectMachineProfile[];
    /** The machine the dialog starts on; This Mac when none. */
    machine?: string | null;
    onCreated: (project: ProjectRecord) => void;
    onClose: () => void;
  }

  let { profiles, machine: startMachine = null, onCreated, onClose }: Props = $props();

  const START_OPTIONS = [
    { value: 'empty', label: 'Empty folder' },
    { value: 'git', label: 'Empty folder with git' },
    { value: 'clone', label: 'Copy of a repository' }
  ];

  const parentScope = createAbortScope();
  let activeOperation: CreateProjectOperationHandle | null = null;

  let open = $state(true);
  // The starting machine is read once: the dialog is mounted per use.
  // svelte-ignore state_referenced_locally
  let machine = $state(startMachine ?? 'local');
  let name = $state('');
  // svelte-ignore state_referenced_locally
  let parent = $state(recentParentFromStore(machine));
  let startWith = $state<string>('git');
  let source = $state('');
  let message = $state('');
  let creating = $state(false);
  let choosing = $state(false);

  const nameError = $derived(name.includes('/') ? 'A name cannot contain /.' : '');
  const canCreate = $derived(
    Boolean(name.trim()) &&
      !nameError &&
      Boolean(parent) &&
      (startWith !== 'clone' || Boolean(source.trim())) &&
      !creating
  );

  $effect(() =>
    untrack(() => {
      void hydrateRecentParent(machine);
      return () => {
        activeOperation?.cancel();
        activeOperation = null;
        parentScope.dispose();
      };
    })
  );

  /** The folder holding the machine's most recently used project, or '' when it has none. */
  function recentParentFromStore(id: string): string {
    const recent = projectDirectoryStore.list
      .filter((project) => project.machine === id && project.lastUsedAt != null)
      .sort((a, b) => (b.lastUsedAt ?? 0) - (a.lastUsedAt ?? 0))[0];
    if (!recent) return '';
    return recent.rootPath.slice(0, recent.rootPath.lastIndexOf('/')) || '/';
  }

  async function hydrateRecentParent(id: string): Promise<void> {
    const signal = parentScope.next();
    try {
      const fromBackend = await readRecentProjectParent(id, signal);
      if (signal.aborted) return;
      if (fromBackend && !parent) parent = fromBackend;
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      // Non-fatal: the user can always pick a folder via Choose…
    }
  }

  function chooseMachine(id: string): void {
    machine = id;
    parent = recentParentFromStore(id);
    message = '';
    void hydrateRecentParent(id);
  }

  async function chooseParent(path: string): Promise<void> {
    parent = path.replace(/(.)\/+$/, '$1');
  }

  function close(): void {
    activeOperation?.cancel();
    activeOperation = null;
    parentScope.dispose();
    open = false;
    onClose();
  }

  function create(): void {
    if (!canCreate) return;
    creating = true;
    message = '';
    const kind: ProjectCreateKind =
      startWith === 'empty' ? 'empty' : startWith === 'clone' ? 'clone' : 'git';
    activeOperation?.cancel();
    activeOperation = startCreateProjectOperation(
      {
        machine,
        parentPath: parent.replace(/\/+$/, '') || '/',
        name: name.trim(),
        kind,
        source: kind === 'clone' ? source.trim() : null
      },
      {
        onSucceeded: (project) => {
          activeOperation = null;
          creating = false;
          open = false;
          onCreated(project);
        },
        onFailed: (errMsg) => {
          activeOperation = null;
          creating = false;
          message = errMsg;
        }
      }
    );
  }
</script>

<Dialog.Root
  bind:open
  onOpenChange={(next) => {
    if (!next) close();
  }}
>
  <Dialog.Content
    class="sm:max-w-[520px]"
    showCloseButton={!creating}
    escapeKeydownBehavior={creating ? 'ignore' : 'close'}
    interactOutsideBehavior={creating ? 'ignore' : 'close'}
  >
    <Dialog.Header>
      <Dialog.Title>New project</Dialog.Title>
      <Dialog.Description>Makes a new folder and adds it as a project.</Dialog.Description>
    </Dialog.Header>
    <form
      class="flex min-w-0 flex-col gap-3"
      onsubmit={(event) => {
        event.preventDefault();
        create();
      }}
    >
      <div class="flex min-w-0 flex-col gap-1.5">
        <Label>Machine</Label>
        <Select.Root type="single" value={machine} onValueChange={chooseMachine} disabled={creating}>
          <Select.Trigger size="sm" class="w-full" aria-label="Machine">
            {projectMachineLabel(machine, profiles, providerOpsStore.localMachineLabel)}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="local" label={providerOpsStore.localMachineLabel} />
            {#each profiles as profile (profile.id)}
              <Select.Item value={profile.id} label={profile.name} />
            {/each}
          </Select.Content>
        </Select.Root>
      </div>
      <div class="flex min-w-0 flex-col gap-1.5">
        <Label for="new-project-name">Name</Label>
        <Input id="new-project-name" bind:value={name} disabled={creating} autocomplete="off" />
        {#if nameError}<p class="text-[13px] text-destructive">{nameError}</p>{/if}
      </div>
      <div class="flex min-w-0 flex-col gap-1.5">
        <Label>Put it in</Label>
        <div class="flex min-w-0 items-center gap-2">
          <span
            class="min-w-0 flex-1 truncate text-[13px] {parent ? '' : 'text-muted-foreground'}"
            title={parent}
          >
            {parent || 'Choose a folder'}
          </span>
          <Button variant="ghost" size="sm" class="shrink-0" disabled={creating} onclick={() => (choosing = true)}>
            Choose…
          </Button>
        </div>
      </div>
      <div class="flex min-w-0 flex-col gap-1.5">
        <Label>Start with</Label>
        <SegmentedControl
          items={START_OPTIONS}
          bind:value={startWith}
          size="sm"
          disabled={creating}
          aria-label="Start with"
          class="w-full"
        />
        {#if startWith === 'clone'}
          <Input
            aria-label="Repository URL or path"
            placeholder="Repository URL or path"
            bind:value={source}
            disabled={creating}
            autocomplete="off"
          />
        {/if}
      </div>
      {#if message}
        <p class="text-[13px] text-destructive" data-testid="new-project-error">{message}</p>
      {/if}
      <Dialog.Footer>
        <Button type="button" variant="ghost" size="sm" onclick={close}>Cancel</Button>
        <Button type="submit" size="sm" disabled={!canCreate}>
          {creating ? (startWith === 'clone' ? 'Copying…' : 'Creating…') : 'Create'}
        </Button>
      </Dialog.Footer>
    </form>
  </Dialog.Content>
</Dialog.Root>

{#if choosing}
  <ProjectsFolderPickerDialog
    {profiles}
    {machine}
    chooseFolder={chooseParent}
    onAdded={() => (choosing = false)}
    onAddRemote={() => {}}
    onManageRemotes={() => {}}
    onClose={() => (choosing = false)}
  />
{/if}

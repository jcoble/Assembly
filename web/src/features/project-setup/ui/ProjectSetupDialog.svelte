<!--
  ProjectSetupDialog.svelte — Unified 540px Project Setup modal mounted once in WorkbenchScreen.
  Supports `mode: 'setup'` (Existing folder, New project, Clone repository) and
  `mode: 'pickFolder'` (machine-locked live folder chooser).
-->
<script lang="ts">
  import CircleAlert from '@lucide/svelte/icons/circle-alert';
  import { tick, untrack } from 'svelte';

  import {
    connectedRemoteMachineNames,
    isMachineConnected,
    isRemoteMachine,
    machineDirectoryStore
  } from '@/entities/machine';
  import {
    projectSetupRequestStore,
    type ProjectSetupCreated,
    type ProjectSetupRequest,
    type ProjectSetupTab
  } from '@/entities/project';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import { ProjectSetupFormController } from '../model/projectSetupFormStore.svelte';
  import LiveFolderPicker from './LiveFolderPicker.svelte';
  import ProjectSetupMachineField, {
    type SetupMachineOption
  } from './ProjectSetupMachineField.svelte';
  import ProjectSetupTabFields from './ProjectSetupTabFields.svelte';

  interface Props {
    onProjectCreated: (
      project: ProjectSetupCreated,
      request: Extract<ProjectSetupRequest, { mode: 'setup' }>
    ) => void;
    onAddRemote?: () => void;
    onManageRemotes?: () => void;
  }

  let { onProjectCreated, onAddRemote, onManageRemotes }: Props = $props();

  const TAB_ITEMS = [
    { value: 'existing', label: 'Existing folder' },
    { value: 'new', label: 'New project' },
    { value: 'clone', label: 'Clone repository' }
  ];

  const isMac =
    typeof navigator !== 'undefined' && /Mac/i.test(navigator.platform || navigator.userAgent);
  const localMachineLabel = isMac ? 'This Mac' : 'This machine';
  const nativePickerShortLabel = isMac ? 'Finder' : 'Browse OS…';

  const form = new ProjectSetupFormController();

  const request = $derived(projectSetupRequestStore.current);
  const requestId = $derived(projectSetupRequestStore.requestId);
  const open = $derived(projectSetupRequestStore.isVisible);
  let initializedRequestId = 0;

  let pickerRef = $state<{ focusFilter: () => Promise<void> } | null>(null);
  let tabFieldsRef = $state<{ focusActiveInput: () => void } | null>(null);

  const remoteOptions = $derived<SetupMachineOption[]>(
    machineDirectoryStore.list
      .filter(isRemoteMachine)
      .map((entry) => ({
        id: entry.name,
        name: entry.name,
        sshTarget: entry.ssh ?? null,
        connected: isMachineConnected(entry)
      }))
  );

  const machineLabel = $derived(
    form.machine === 'local'
      ? localMachineLabel
      : remoteOptions.find((entry) => entry.id === form.machine)?.name ?? form.machine
  );

  const dialogSubtitle = $derived(
    form.activeTab === 'existing'
      ? 'Connect an existing folder or Git repository with its own Assembly name.'
      : form.activeTab === 'new'
        ? 'Create a new folder and initialize Git right away.'
        : 'Clone a remote repository and register it with your chosen project name.'
  );

  const pickerTitle = $derived(
    request?.mode === 'pickFolder' ? request.title || 'Choose folder' : 'Choose folder'
  );
  const pickerConfirmLabel = $derived(
    request?.mode === 'pickFolder' ? request.confirmLabel || '' : ''
  );

  $effect(() => {
    const currentReq = request;
    const currentId = requestId;
    const visible = open;
    const pendingMachine = projectSetupRequestStore.pendingAutoSelectMachine;
    untrack(() => {
      if (!currentReq) {
        initializedRequestId = 0;
        form.cancelPending();
        form.submitting = false;
        return;
      }
      if (currentId !== initializedRequestId) {
        initializedRequestId = currentId;
        form.resetForRequest(currentReq);
      } else if (!visible) {
        form.cancelPending();
      }
      if (visible && pendingMachine) {
        const autoSelect = projectSetupRequestStore.consumePendingAutoSelectMachine();
        if (autoSelect) {
          form.setMachine(autoSelect);
        }
      }
    });
  });

  // Live inspection for Existing folder path (local & remote via `projects/inspectPath`).
  $effect(() => {
    if (!open || request?.mode !== 'setup' || form.activeTab !== 'existing') return;
    const owner = form.machine;
    const resolved = form.existingResolvedPath;
    untrack(() => {
      void form.inspectExisting(owner, resolved);
    });
  });

  // Live Parent-Repo Guard inspection for New project & Clone tabs (local & remote).
  $effect(() => {
    if (
      !open ||
      request?.mode !== 'setup' ||
      (form.activeTab !== 'new' && form.activeTab !== 'clone')
    ) {
      return;
    }
    const owner = form.machine;
    const resolved = form.parentResolvedPath;
    untrack(() => {
      void form.inspectParent(owner, resolved);
    });
  });

  $effect(() => untrack(() => () => form.dispose()));

  async function focusPrimaryField(): Promise<void> {
    await tick();
    if (form.view === 'picker') {
      await pickerRef?.focusFilter();
      return;
    }
    tabFieldsRef?.focusActiveInput();
  }

  function handleOpenAutoFocus(event: Event): void {
    event.preventDefault();
    void focusPrimaryField();
  }

  function handleEscapeKeydown(event: KeyboardEvent): void {
    if (form.submitting) {
      event.preventDefault();
      return;
    }
    if (request?.mode === 'setup' && form.view === 'picker') {
      event.preventDefault();
      form.view = 'form';
      form.pickerError = '';
      void focusPrimaryField();
    }
  }

  function close(): void {
    form.cancelPending();
    form.submitting = false;
    form.submitError = '';
    form.operationStatus = '';
    form.pickerError = '';
    projectSetupRequestStore.close();
  }

  function suspendForAddRemote(): void {
    form.cancelPending();
    projectSetupRequestStore.suspendForAddRemote(
      connectedRemoteMachineNames(machineDirectoryStore.list)
    );
  }

  function suspendForManageRemotes(): void {
    form.cancelPending();
    projectSetupRequestStore.suspendForManageRemotes();
  }

  async function handlePickerConfirm(pickedPath: string): Promise<void> {
    const ok = await form.confirmPicker(pickedPath, close);
    if (ok && request?.mode === 'setup') {
      void focusPrimaryField();
    }
  }
</script>

<Dialog.Root
  {open}
  onOpenChange={(next) => {
    if (!next && !form.submitting && !projectSetupRequestStore.isSuspended) close();
  }}
>
  <Dialog.Content
    class="sm:max-w-[540px]"
    data-occludes-chat=""
    data-testid="project-setup-dialog"
    showCloseButton={!form.submitting && form.view === 'form'}
    onOpenAutoFocus={handleOpenAutoFocus}
    onEscapeKeydown={handleEscapeKeydown}
    interactOutsideBehavior={form.submitting ? 'ignore' : 'close'}
  >
    {#if form.view === 'picker'}
      <Dialog.Title class="sr-only">{pickerTitle}</Dialog.Title>
      <Dialog.Description class="sr-only">
        Browse and filter directories on {machineLabel}.
      </Dialog.Description>
      <LiveFolderPicker
        bind:this={pickerRef}
        machine={form.machine}
        {machineLabel}
        initialPath={form.pickerInitialPath}
        title={pickerTitle}
        confirmLabel={pickerConfirmLabel}
        showBack={request?.mode === 'setup'}
        confirming={form.submitting}
        externalError={form.pickerError}
        onHomeResolved={(m, home) => form.recordHome(m, home)}
        onBack={() => {
          form.view = 'form';
          form.pickerError = '';
          void focusPrimaryField();
        }}
        onCancel={() => {
          if (request?.mode === 'setup') {
            form.view = 'form';
            form.pickerError = '';
            void focusPrimaryField();
          } else {
            close();
          }
        }}
        onConfirm={handlePickerConfirm}
      />
    {:else}
      <Dialog.Header>
        <Dialog.Title>Add project</Dialog.Title>
        <Dialog.Description>{dialogSubtitle}</Dialog.Description>
      </Dialog.Header>

      <form
        class="flex min-w-0 flex-col gap-3.5"
        onsubmit={(event) => {
          event.preventDefault();
          void form.submit(onProjectCreated);
        }}
      >
        <SegmentedControl
          items={TAB_ITEMS}
          value={form.activeTab}
          disabled={form.submitting}
          aria-label="Project setup mode"
          class="w-full"
          onValueChange={(next) => {
            form.activeTab = next as ProjectSetupTab;
            form.submitError = '';
            void focusPrimaryField();
          }}
        />

        <ProjectSetupMachineField
          value={form.machine}
          remotes={remoteOptions}
          disabled={form.submitting}
          onChange={(nextMachine) => form.setMachine(nextMachine)}
          onAddRemote={onAddRemote
            ? () => {
                suspendForAddRemote();
                onAddRemote();
              }
            : undefined}
          onManageRemotes={onManageRemotes
            ? () => {
                suspendForManageRemotes();
                onManageRemotes();
              }
            : undefined}
        />

        <ProjectSetupTabFields
          bind:this={tabFieldsRef}
          {form}
          {nativePickerShortLabel}
          onOpenInlinePicker={(target) => form.openInlinePicker(target)}
          onOpenNativeExisting={() => void form.pickNativeExisting()}
          onGuardSwitchToExisting={(repoRoot, repoName) => {
            form.switchGuardToExisting(repoRoot, repoName);
            void focusPrimaryField();
          }}
        />

        {#if form.submitError}
          <div class="submit-error" role="alert" data-testid="project-setup-error">
            <CircleAlert size={14} class="shrink-0" />
            <span>{form.submitError}</span>
          </div>
        {/if}

        <Dialog.Footer>
          <Button type="button" variant="ghost" size="sm" onclick={close}>Cancel</Button>
          <Button
            type="submit"
            size="sm"
            disabled={!form.canSubmit}
            data-testid="project-setup-submit"
          >
            {#if form.submitting}
              {form.activeTab === 'clone'
                ? 'Cloning…'
                : form.activeTab === 'new'
                  ? 'Creating…'
                  : 'Adding…'}
            {:else if form.activeTab === 'existing'}
              {form.existingInspection?.existingProject ? 'Use project' : 'Add project'}
            {:else if form.activeTab === 'new'}
              Create project
            {:else}
              Clone &amp; add
            {/if}
          </Button>
        </Dialog.Footer>
      </form>
    {/if}
  </Dialog.Content>
</Dialog.Root>

<style>
  .submit-error {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    border-radius: var(--radius-sm);
    background: var(--color-bad-bg);
    border: 1px solid color-mix(in srgb, var(--color-bad) 36%, transparent);
    color: var(--color-bad);
    font-size: 12.5px;
  }
</style>

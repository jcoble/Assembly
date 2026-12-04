<!--
  ProjectSetupTabFields.svelte — renders the active tab's form inputs (Existing folder,
  New project with Git init & Parent-Repo Guard, or Clone repository with progress).
-->
<script lang="ts">
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { Label } from '@/shared/ui/label';
  import { Switch } from '@/shared/ui/switch';
  import { suggestProjectTitleFromUrl } from '../model/folderFilter';
  import type { ProjectSetupFormController } from '../model/projectSetupFormStore.svelte';
  import FolderInspectionBadge from './FolderInspectionBadge.svelte';
  import ParentRepoGuardBanner from './ParentRepoGuardBanner.svelte';

  interface Props {
    form: ProjectSetupFormController;
    nativePickerShortLabel: string;
    onOpenInlinePicker: (target: 'existing' | 'parent') => void;
    onOpenNativeExisting: () => void;
    onGuardSwitchToExisting: (repoRoot: string, repoName: string) => void;
  }

  let {
    form,
    nativePickerShortLabel,
    onOpenInlinePicker,
    onOpenNativeExisting,
    onGuardSwitchToExisting
  }: Props = $props();

  let existingPathEl = $state<HTMLInputElement | null>(null);
  let newNameEl = $state<HTMLInputElement | null>(null);
  let cloneUrlEl = $state<HTMLInputElement | null>(null);

  export function focusActiveInput(): void {
    if (form.activeTab === 'existing') existingPathEl?.focus();
    else if (form.activeTab === 'new') newNameEl?.focus();
    else cloneUrlEl?.focus();
  }
</script>

{#if form.activeTab === 'existing'}
  <div class="flex min-w-0 flex-col gap-1.5">
    <div class="field-label-row">
      <Label for="setup-existing-path">Folder</Label>
      <span class="field-hint">Git repo, linked worktree, or plain folder</span>
    </div>
    <div class="flex min-w-0 items-center gap-1.5">
      <Input
        id="setup-existing-path"
        bind:ref={existingPathEl}
        value={form.existingPath}
        oninput={(event) => form.setExistingPath((event.currentTarget as HTMLInputElement).value)}
        placeholder="~/dev/work/my-project"
        class="min-w-0 flex-1 font-mono text-[12.5px]"
        disabled={form.submitting}
        autocomplete="off"
        data-testid="setup-existing-path"
      />
      <Button
        type="button"
        variant="secondary"
        size="sm"
        disabled={form.submitting}
        onclick={() => onOpenInlinePicker('existing')}
        data-testid="setup-browse-existing"
      >
        Browse…
      </Button>
      {#if form.machine === 'local'}
        <Button
          type="button"
          variant="secondary"
          size="sm"
          disabled={form.submitting}
          onclick={onOpenNativeExisting}
        >
          {nativePickerShortLabel}
        </Button>
      {/if}
    </div>
  </div>

  <FolderInspectionBadge
    status={form.existingInspectStatus}
    result={form.existingInspection}
    errorMessage={form.existingInspectError}
    requestedPath={form.existingResolvedPath}
  />

  <div class="flex min-w-0 flex-col gap-1.5">
    <div class="field-label-row">
      <Label for="setup-existing-title" class="shrink-0 whitespace-nowrap">Project name</Label>
      <span class="field-hint">Stays fixed across worktrees &amp; branches</span>
    </div>
    <Input
      id="setup-existing-title"
      value={form.existingTitle}
      oninput={(event) => form.setExistingTitle((event.currentTarget as HTMLInputElement).value)}
      placeholder="Display name in Assembly"
      disabled={form.submitting}
      autocomplete="off"
      data-testid="setup-existing-title"
    />
  </div>
{:else if form.activeTab === 'new'}
  <div class="flex min-w-0 flex-col gap-1.5">
    <div class="field-label-row">
      <Label for="setup-new-name" class="shrink-0 whitespace-nowrap">Project name</Label>
      {#if form.newFolderPreview}
        <span class="field-hint mono-hint" title={form.newFolderPreview}>
          Folder: {form.newFolderPreview}
        </span>
      {/if}
    </div>
    <Input
      id="setup-new-name"
      bind:ref={newNameEl}
      value={form.newName}
      oninput={(event) => form.setNewName((event.currentTarget as HTMLInputElement).value)}
      placeholder="billing-service"
      disabled={form.submitting}
      autocomplete="off"
      data-testid="setup-new-name"
    />
    {#if form.newNameError}
      <p class="field-error">{form.newNameError}</p>
    {/if}
  </div>

  <div class="flex min-w-0 flex-col gap-1.5">
    <Label for="setup-new-parent">Location (parent folder)</Label>
    <div class="flex min-w-0 items-center gap-1.5">
      <Input
        id="setup-new-parent"
        value={form.parentPath}
        oninput={(event) => form.setParentPath((event.currentTarget as HTMLInputElement).value)}
        placeholder="~/dev/work"
        class="min-w-0 flex-1 font-mono text-[12.5px]"
        disabled={form.submitting}
        autocomplete="off"
        data-testid="setup-parent-path"
      />
      <Button
        type="button"
        variant="secondary"
        size="sm"
        disabled={form.submitting}
        onclick={() => onOpenInlinePicker('parent')}
        data-testid="setup-choose-parent"
      >
        Choose…
      </Button>
    </div>
    {#if form.parentInspectStatus === 'error' && form.parentInspectError}
      <p class="field-error">{form.parentInspectError}</p>
    {/if}
  </div>

  {#if form.parentGuard.blocked}
    <ParentRepoGuardBanner
      guard={form.parentGuard}
      currentParentPath={form.parentResolvedPath}
      disabled={form.submitting}
      onSwitchToExisting={onGuardSwitchToExisting}
      onUseParent={(suggested) => form.useGuardParent(suggested)}
    />
  {/if}

  <div class="toggle-card">
    <div class="toggle-copy">
      <span class="toggle-title">Initialize Git repository</span>
      <span class="toggle-desc">
        Runs <code>git init -b main</code> immediately so Source Control &amp; worktrees are ready right away.
      </span>
    </div>
    <Switch
      checked={form.initGit}
      onCheckedChange={(checked) => form.setInitGit(checked)}
      disabled={form.submitting}
      aria-label="Initialize Git repository"
      data-testid="setup-init-git"
    />
  </div>
{:else}
  <div class="flex min-w-0 flex-col gap-1.5">
    <Label for="setup-clone-url">Repository URL</Label>
    <Input
      id="setup-clone-url"
      bind:ref={cloneUrlEl}
      value={form.cloneUrl}
      oninput={(event) => form.setCloneUrl((event.currentTarget as HTMLInputElement).value)}
      placeholder="https://github.com/owner/repo.git"
      class="font-mono text-[12.5px]"
      disabled={form.submitting}
      autocomplete="off"
      data-testid="setup-clone-url"
    />
  </div>

  <div class="flex min-w-0 flex-col gap-1.5">
    <div class="field-label-row">
      <Label for="setup-clone-title" class="shrink-0 whitespace-nowrap">Project name</Label>
      <span class="field-hint">Independent display name in Assembly</span>
    </div>
    <Input
      id="setup-clone-title"
      value={form.cloneTitle}
      oninput={(event) => form.setCloneTitle((event.currentTarget as HTMLInputElement).value)}
      placeholder={suggestProjectTitleFromUrl(form.cloneUrl) || 'Repository name'}
      disabled={form.submitting}
      autocomplete="off"
      data-testid="setup-clone-title"
    />
    {#if form.cloneNameError}
      <p class="field-error">{form.cloneNameError}</p>
    {/if}
  </div>

  <div class="flex min-w-0 flex-col gap-1.5">
    <Label for="setup-clone-parent">Location (parent folder)</Label>
    <div class="flex min-w-0 items-center gap-1.5">
      <Input
        id="setup-clone-parent"
        value={form.parentPath}
        oninput={(event) => form.setParentPath((event.currentTarget as HTMLInputElement).value)}
        placeholder="~/dev/work"
        class="min-w-0 flex-1 font-mono text-[12.5px]"
        disabled={form.submitting}
        autocomplete="off"
        data-testid="setup-clone-parent"
      />
      <Button
        type="button"
        variant="secondary"
        size="sm"
        disabled={form.submitting}
        onclick={() => onOpenInlinePicker('parent')}
      >
        Choose…
      </Button>
    </div>
    {#if form.parentInspectStatus === 'error' && form.parentInspectError}
      <p class="field-error">{form.parentInspectError}</p>
    {/if}
  </div>

  {#if form.parentGuard.blocked}
    <ParentRepoGuardBanner
      guard={form.parentGuard}
      currentParentPath={form.parentResolvedPath}
      disabled={form.submitting}
      onSwitchToExisting={onGuardSwitchToExisting}
      onUseParent={(suggested) => form.useGuardParent(suggested)}
    />
  {/if}

  {#if form.submitting && form.operationStatus}
    <div class="progress-card" data-testid="setup-clone-progress">
      <span class="progress-label">{form.operationStatus}</span>
      <div class="progress-track">
        <div class="progress-bar"></div>
      </div>
    </div>
  {/if}
{/if}

<style>
  .field-label-row { display: flex; align-items: baseline; justify-content: space-between; gap: 10px; min-width: 0; }
  .field-hint { min-width: 0; font-size: 11.5px; color: var(--color-text-3); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .mono-hint { font-family: var(--font-mono); font-size: 11px; }
  .field-error { margin: 0; font-size: 12px; color: var(--color-bad); }
  .toggle-card { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 10px 12px; border-radius: var(--radius-md); background: var(--color-elevated); border: 1px solid var(--color-border); }
  .toggle-copy { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
  .toggle-title { font-size: 12.5px; font-weight: 600; color: var(--color-text); }
  .toggle-desc { font-size: 11.5px; line-height: 1.4; color: var(--color-text-3); }
  .toggle-desc code { font-family: var(--font-mono); font-size: 11px; color: var(--color-text-2); }
  .progress-card { display: flex; flex-direction: column; gap: 6px; padding: 9px 11px; border-radius: var(--radius-sm); background: var(--color-elevated); border: 1px solid var(--color-border); }
  .progress-label { font-size: 12px; color: var(--color-text-2); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .progress-track { height: 4px; width: 100%; border-radius: 999px; background: rgba(255, 255, 255, 0.08); overflow: hidden; }
  .progress-bar { height: 100%; width: 55%; border-radius: 999px; background: var(--color-accent); }
</style>

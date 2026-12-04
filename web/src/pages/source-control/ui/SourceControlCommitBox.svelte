<script lang="ts">
  /**
   * Commit message box, Amend toggle, Draft message action, Stage All / Commit buttons,
   * and live action status / error banner for `SourceControlPanel`.
   */
  import Sparkles from '@lucide/svelte/icons/sparkles';
  import {
    hasStagedChanges,
    type GitPanelState,
    type GitRepositoryService,
    type GitWorkingFile
  } from '@/entities/git-repository';
  import { Button } from '@/shared/ui/button';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    panel: GitPanelState;
    service: GitRepositoryService;
    files: GitWorkingFile[];
    totalChanged: number;
    canChange: boolean;
    cannotChangeReason: string;
    busy: boolean;
    cancellableBusy: boolean;
    suppressActionError?: boolean;
  }

  let {
    panel,
    service,
    files,
    totalChanged,
    canChange,
    cannotChangeReason,
    busy,
    cancellableBusy,
    suppressActionError = false
  }: Props = $props();

  const stillRunning = 'Wait for the current source-control action to finish.';
  const staged = $derived(hasStagedChanges(panel.status));
  const stageablePaths = $derived(
    files
      .filter((file) => file.worktreeStatus !== '' || file.badge === '?')
      .map((file) => file.relativePath)
  );
  const canStageAll = $derived(canChange && !busy && stageablePaths.length > 0);
  const canCommit = $derived(canChange && !busy && staged && panel.commitMessage.trim() !== '');
  const canAmend = $derived(canChange && !busy);
  const canDraftMessage = $derived(canChange && !busy && files.length > 0);

  const stageHint = $derived.by(() => {
    if (!canChange) return cannotChangeReason;
    if (busy) return stillRunning;
    if (stageablePaths.length === 0) {
      return totalChanged > files.length
        ? 'Only the files listed can be staged here; commit, stash or ignore files to see the rest.'
        : 'Everything is already staged.';
    }
    return `Stage ${stageablePaths.length === 1 ? 'the one changed file' : `all ${stageablePaths.length} changed files`}`;
  });

  const commitHint = $derived.by(() => {
    if (!canChange) return cannotChangeReason;
    if (busy) return stillRunning;
    if (panel.amend) {
      return panel.commitMessage.trim() === ''
        ? 'Rewrite the last commit and keep its message. Do not amend a commit that is already pushed.'
        : 'Rewrite the last commit. Do not amend a commit that is already pushed and shared.';
    }
    if (!staged) return 'Stage something first — a commit takes what is staged.';
    if (panel.commitMessage.trim() === '') return 'Type a commit message first.';
    return 'Commit the staged files';
  });

  function stageAll(): void {
    if (!canStageAll) return;
    if (totalChanged <= files.length) void service.stageAll();
    else void service.stagePaths(stageablePaths);
  }

  function commit(): void {
    if (panel.amend) {
      if (!canAmend) return;
      void service.amendCommit();
      return;
    }
    if (!canCommit) return;
    void service.commit();
  }

  function commitOnShortcut(event: KeyboardEvent): void {
    if (event.key !== 'Enter' || !(event.metaKey || event.ctrlKey)) return;
    event.preventDefault();
    commit();
  }
</script>

<label class="flex flex-col gap-1">
  <span class="sr-only">Commit message</span>
  <textarea
    bind:value={panel.commitMessage}
    rows="3"
    data-testid="source-control-commit-message"
    placeholder="Message. Press Command-Enter to commit."
    disabled={!canChange}
    onkeydown={commitOnShortcut}
    class="dark:bg-input/30 border-input focus-visible:border-(color:--focus-border)
           w-full min-w-0 resize-y rounded-lg border bg-transparent px-2.5 py-1.5 text-[13px]
           leading-snug outline-none transition-colors placeholder:text-muted-foreground
           disabled:pointer-events-none disabled:opacity-50"
  ></textarea>
</label>

<div class="flex items-center justify-between gap-2">
  <label
    class="flex shrink-0 items-center gap-1.5 text-sm text-muted-foreground"
    title="Rewrite the last commit instead of adding one. Never do this to a commit that is already pushed and shared."
  >
    <Switch
      size="sm"
      disabled={!canChange}
      checked={panel.amend}
      onCheckedChange={(on) => service.setAmend(on)}
      data-testid="source-control-amend-toggle"
    />
    Amend
  </label>
  <Button
    variant="ghost"
    size="xs"
    class="gap-1 px-1.5 text-xs text-muted-foreground"
    disabled={!canDraftMessage}
    title={canDraftMessage
      ? 'Draft a commit message from the current changes'
      : 'Make changes first to draft a commit message'}
    data-testid="source-control-draft-message"
    onclick={() => service.draftCommitMessage()}
  >
    {#if panel.actionBusy === 'draft'}
      <WorkingSpinner size={12} />
    {:else}
      <Sparkles class="size-3" aria-hidden="true" />
    {/if}
    Draft
  </Button>
</div>

<div class="flex items-center gap-2">
  <Button
    variant="secondary"
    size="sm"
    class="flex-1 rounded-full"
    disabled={!canStageAll}
    title={stageHint}
    data-testid="source-control-stage-all"
    onclick={stageAll}
  >
    Stage All
  </Button>
  <Button
    variant={(panel.amend ? canAmend : canCommit) ? 'default' : 'secondary'}
    size="sm"
    class="flex-1 rounded-full"
    disabled={panel.amend ? !canAmend : !canCommit}
    title={commitHint}
    data-testid="source-control-commit"
    onclick={commit}
  >
    {panel.amend ? 'Amend' : 'Commit'}
  </Button>
</div>

{#if panel.actionError !== '' && !suppressActionError}
  <p class="text-sm text-[var(--color-bad)]" role="alert">{panel.actionError}</p>
{:else if panel.actionStatus !== ''}
  <div class="flex items-center gap-2 text-sm text-muted-foreground">
    <span class="min-w-0 flex-1">{panel.actionStatus}</span>
    {#if cancellableBusy}
      <Button variant="ghost" size="xs" onclick={() => service.cancelOperation()}>
        Cancel
      </Button>
    {/if}
  </div>
{/if}

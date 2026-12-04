<!--
  ParentRepoGuardBanner.svelte — inline amber guard shown in New project & Clone tabs when the
  chosen parent folder sits inside an existing Git repository, with 1-click recovery actions.
-->
<script lang="ts">
  import ArrowRight from '@lucide/svelte/icons/arrow-right';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';

  import { Button } from '@/shared/ui/button';
  import { normalizeFolderPath, type ParentRepoGuardState } from '../model/folderFilter';

  interface Props {
    guard: Extract<ParentRepoGuardState, { blocked: true }>;
    currentParentPath: string;
    disabled?: boolean;
    onSwitchToExisting: (repoRoot: string, repoName: string) => void;
    onUseParent: (suggestedParent: string) => void;
  }

  let {
    guard,
    currentParentPath,
    disabled = false,
    onSwitchToExisting,
    onUseParent
  }: Props = $props();

  const canUseParent = $derived(
    Boolean(guard.suggestedParent) &&
      normalizeFolderPath(guard.suggestedParent) !== normalizeFolderPath(currentParentPath)
  );
</script>

<div class="repo-guard" role="alert" data-testid="parent-repo-guard">
  <div class="repo-guard-head">
    <TriangleAlert size={15} class="guard-icon shrink-0" />
    <p class="repo-guard-copy">
      <strong>“{guard.repoName}”</strong>
      {#if guard.isLinkedWorktree}
        is a Git worktree.
      {:else}
        is already a Git repository.
      {/if}
      A new project cannot be created inside an existing repo.
    </p>
  </div>
  <div class="repo-guard-actions">
    <Button
      type="button"
      size="sm"
      {disabled}
      data-testid="guard-switch-existing"
      onclick={() => onSwitchToExisting(guard.repoRoot, guard.repoName)}
    >
      Switch to Existing folder with “{guard.repoName}”
      <ArrowRight size={13} />
    </Button>
    {#if canUseParent}
      <Button
        type="button"
        variant="secondary"
        size="sm"
        {disabled}
        class="max-w-full justify-start"
        data-testid="guard-use-parent"
        onclick={() => onUseParent(guard.suggestedParent)}
      >
        <span class="truncate">Use parent {guard.suggestedParent}</span>
      </Button>
    {/if}
  </div>
</div>

<style>
  .repo-guard {
    display: flex;
    flex-direction: column;
    gap: 10px;
    padding: 10px 12px;
    border-radius: var(--radius-md);
    background: var(--color-attention-bg);
    border: 1px solid color-mix(in srgb, var(--color-attention) 42%, transparent);
  }

  .repo-guard-head {
    display: flex;
    align-items: flex-start;
    gap: 8px;
  }

  .repo-guard-head :global(.guard-icon) {
    color: var(--color-attention);
    margin-top: 2px;
  }

  .repo-guard-copy {
    margin: 0;
    font-size: 12.5px;
    line-height: 1.4;
    color: var(--color-text);
  }

  .repo-guard-copy strong {
    color: var(--color-attention);
    font-weight: 600;
  }

  .repo-guard-actions {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 6px;
  }
</style>

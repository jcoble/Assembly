<!--
  FolderInspectionBadge.svelte — inline status strip under the Existing folder path input,
  driven by `.NET` `projects/inspectPath` (Git repo, linked worktree, plain folder, or already added).
-->
<script lang="ts">
  import Check from '@lucide/svelte/icons/check';
  import CircleAlert from '@lucide/svelte/icons/circle-alert';
  import Folder from '@lucide/svelte/icons/folder';
  import GitBranch from '@lucide/svelte/icons/git-branch';
  import Info from '@lucide/svelte/icons/info';

  import { folderBaseName, normalizeFolderPath, shortDisplayPath } from '../model/folderFilter';
  import type { InspectPathResponse } from '../api/projectSetupSocket';

  interface Props {
    status: 'idle' | 'loading' | 'ready' | 'error';
    result: InspectPathResponse | null;
    errorMessage: string;
    requestedPath?: string;
  }

  let { status, result, errorMessage, requestedPath = '' }: Props = $props();

  function formatRepoKey(repoKey: string | null | undefined): string {
    if (!repoKey) return '';
    return repoKey
      .replace(/^https?:\/\/github\.com\//i, '')
      .replace(/^git@github\.com:/i, '')
      .replace(/\.git$/i, '')
      .replace(/\/+$/, '');
  }

  const repoDisplay = $derived(formatRepoKey(result?.inspection?.repoKey));
  const branchDisplay = $derived(result?.inspection?.branch?.trim() || '');
  const normalizedRequested = $derived(normalizeFolderPath(requestedPath));
  const normalizedInspectedRoot = $derived(
    result?.inspection?.rootPath ? normalizeFolderPath(result.inspection.rootPath) : ''
  );
  const isNestedInGitRepo = $derived(
    Boolean(
      result?.inspection?.isGit &&
        normalizedRequested &&
        normalizedInspectedRoot &&
        normalizedInspectedRoot !== normalizedRequested
    )
  );
  const repoTitle = $derived(
    result?.inspection?.title?.trim() || folderBaseName(normalizedInspectedRoot) || 'repository'
  );
</script>

{#if status === 'loading'}
  <div class="inspect-badge neutral" data-testid="folder-inspection-loading">
    <span class="inspect-text muted">Checking folder…</span>
  </div>
{:else if status === 'error' && errorMessage}
  <div class="inspect-badge error" role="alert" data-testid="folder-inspection-error">
    <CircleAlert size={14} class="shrink-0" />
    <span class="inspect-text">{errorMessage}</span>
  </div>
{:else if status === 'ready' && result}
  {#if result.existingProject}
    <div class="inspect-badge info" data-testid="folder-inspection-existing">
      <Info size={14} class="shrink-0" />
      <span class="inspect-text">
        Already in Projects as <strong>{result.existingProject.title}</strong>
      </span>
      <span class="inspect-pill info-pill">Added</span>
    </div>
  {:else if isNestedInGitRepo}
    <div
      class="inspect-badge good"
      title={normalizedInspectedRoot}
      data-testid="folder-inspection-nested-git"
    >
      <Check size={14} class="shrink-0" />
      <span class="inspect-text wrap">
        Inside Git repository <strong>“{repoTitle}”</strong> — will add
        <code class="root-path">{shortDisplayPath(normalizedInspectedRoot)}</code>
      </span>
      <span class="inspect-pill good-pill">Ready</span>
    </div>
  {:else if result.isLinkedWorktree}
    <div class="inspect-badge good" data-testid="folder-inspection-worktree">
      <GitBranch size={14} class="shrink-0" />
      <span class="inspect-text">
        <strong>Linked Git worktree</strong>
        {#if branchDisplay}
          <span class="sep">·</span>
          <span>branch {branchDisplay}</span>
        {/if}
        {#if result.mainCheckoutPath}
          <span class="sep">·</span>
          <span class="muted">main: {shortDisplayPath(result.mainCheckoutPath)}</span>
        {/if}
      </span>
      <span class="inspect-pill good-pill">Ready</span>
    </div>
  {:else if result.inspection.isGit}
    <div class="inspect-badge good" data-testid="folder-inspection-git">
      <Check size={14} class="shrink-0" />
      <span class="inspect-text">
        <strong>Git repository</strong>
        {#if branchDisplay}
          <span class="sep">·</span>
          <span>branch {branchDisplay}</span>
        {:else if result.inspection.unborn}
          <span class="sep">·</span>
          <span>unborn repository</span>
        {/if}
        {#if repoDisplay}
          <span class="sep">·</span>
          <span class="muted">{repoDisplay}</span>
        {/if}
      </span>
      <span class="inspect-pill good-pill">Ready</span>
    </div>
  {:else}
    <div class="inspect-badge neutral" data-testid="folder-inspection-plain">
      <Folder size={14} class="shrink-0" />
      <span class="inspect-text">
        <strong>Plain folder</strong>
        <span class="sep">·</span>
        <span class="muted">Not a Git repository</span>
      </span>
      <span class="inspect-pill neutral-pill">Ready</span>
    </div>
  {/if}
{/if}

<style>
  .inspect-badge {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    border-radius: var(--radius-sm);
    border: 1px solid var(--color-border);
    font-size: 12px;
    line-height: 1.35;
  }

  .inspect-badge.good {
    background: var(--color-good-bg);
    border-color: color-mix(in srgb, var(--color-good) 32%, transparent);
    color: var(--color-good);
  }

  .inspect-badge.neutral {
    background: var(--color-elevated);
    border-color: var(--color-border);
    color: var(--color-text-2);
  }

  .inspect-badge.info {
    background: var(--color-live-bg);
    border-color: color-mix(in srgb, var(--color-live) 34%, transparent);
    color: var(--color-live);
  }

  .inspect-badge.error {
    background: var(--color-bad-bg);
    border-color: color-mix(in srgb, var(--color-bad) 36%, transparent);
    color: var(--color-bad);
  }

  .inspect-text {
    min-width: 0;
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--color-text);
  }

  .inspect-badge.error .inspect-text {
    white-space: normal;
    color: var(--color-bad);
  }

  .inspect-text.wrap {
    white-space: normal;
  }

  .root-path {
    font-family: var(--font-mono);
    font-size: 11.5px;
    color: var(--color-text-2);
  }

  .inspect-text strong {
    font-weight: 600;
  }

  .sep {
    margin: 0 4px;
    color: var(--color-text-3);
  }

  .muted {
    color: var(--color-text-2);
  }

  .inspect-pill {
    flex-shrink: 0;
    padding: 1px 7px;
    border-radius: 999px;
    font-size: 11px;
    font-weight: 600;
  }

  .good-pill {
    background: color-mix(in srgb, var(--color-good) 20%, transparent);
    color: var(--color-good);
  }

  .neutral-pill {
    background: rgba(255, 255, 255, 0.08);
    color: var(--color-text-2);
  }

  .info-pill {
    background: color-mix(in srgb, var(--color-live) 20%, transparent);
    color: var(--color-live);
  }
</style>

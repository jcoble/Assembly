<script lang="ts">
  import {
    describeCommitFiles,
    isUnreadableGitPath,
    splitRepositoryPath,
    summarizeCommitFiles,
    type GitCommitFileEntry,
    type GitCommitFilesEntry
  } from '@/entities/git-repository';

  interface Props {
    sha: string;
    isMerge: boolean;
    entry: GitCommitFilesEntry;
    graphWidth: number;
    selectedCommitSha: string;
    selectedRelativePath: string;
    onPickFile: (sha: string, file: GitCommitFileEntry) => void;
    onOpenMenu: (sha: string, file: GitCommitFileEntry, event: MouseEvent) => void;
  }

  let {
    sha,
    isMerge,
    entry,
    graphWidth,
    selectedCommitSha,
    selectedRelativePath,
    onPickFile,
    onOpenMenu
  }: Props = $props();

  const sentence = $derived(describeCommitFiles(entry, isMerge));

  function badgeTone(badge: string): string {
    if (badge === 'A') return 'var(--color-good)';
    if (badge === 'D') return 'var(--color-bad)';
    if (badge === 'R' || badge === 'C') return 'var(--color-accent)';
    return 'var(--color-attention)';
  }
</script>

<div class="files" style="padding-left: {graphWidth + 8}px">
  {#if sentence}
    <p class="files-note">{sentence}</p>
  {:else}
    <p class="files-note">{summarizeCommitFiles(entry.files)} in this commit</p>
    {#each entry.files as file (file.relativePath)}
      {@const parts = splitRepositoryPath(file.relativePath)}
      {@const unreadable = isUnreadableGitPath(file.relativePath)}
      {@const chosen = selectedCommitSha === sha && selectedRelativePath === file.relativePath}
      <button
        type="button"
        class="file-row"
        class:chosen
        class:unreadable
        title={unreadable
          ? 'This file has a name git could not print in plain letters.'
          : `${file.relativePath} — ${file.status}`}
        onclick={() => onPickFile(sha, file)}
        oncontextmenu={(event) => onOpenMenu(sha, file, event)}
      >
        <span class="file-name">{parts.name}</span>
        {#if parts.folder}<span class="file-folder">{parts.folder}</span>{/if}
        <span class="file-badge" style="color: {badgeTone(file.badge)}">
          {file.badge || '·'}
        </span>
      </button>
    {/each}
  {/if}
</div>

<style>
  .files {
    display: flex;
    flex-direction: column;
    padding-bottom: 4px;
    background: color-mix(in srgb, var(--color-elevated) 40%, var(--color-surface));
    border-bottom: 1px solid var(--color-border);
  }

  .files-note {
    padding: 3px 10px 3px 0;
    font-size: 12px;
    line-height: 16px;
    color: var(--color-text-3);
  }

  .file-row {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 2px 10px 2px 4px;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    text-align: left;
    cursor: pointer;
  }

  .file-row:hover {
    background: var(--color-hover);
  }

  .file-row.chosen {
    background: var(--color-selected);
  }

  .file-row.unreadable {
    opacity: 0.7;
  }

  .file-name {
    flex: 0 0 auto;
    font-size: 13px;
    line-height: 17px;
  }

  .file-folder {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 12px;
    line-height: 16px;
    color: var(--color-text-3);
  }

  .file-badge {
    margin-left: auto;
    flex: 0 0 auto;
    width: 12px;
    text-align: center;
    font-size: 12px;
    line-height: 16px;
    font-weight: 500;
  }
</style>

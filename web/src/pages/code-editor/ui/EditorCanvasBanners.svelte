<script lang="ts">
  /**
   * Conflict, outside-project read-only, and inline error banners displayed at the top of the editor canvas.
   * Split from `EditorPanel.svelte` to stay well under the 600-line file cap.
   */
  interface Props {
    conflict: string | null;
    readOnly: boolean;
    hasPreview: boolean;
    isImage: boolean;
    error: string | null;
    onReloadConflict: () => void;
    onOverwriteConflict: () => void;
    onUnlockReadOnly: () => void;
    onRetryRead: () => void;
  }

  let {
    conflict,
    readOnly,
    hasPreview,
    isImage,
    error,
    onReloadConflict,
    onOverwriteConflict,
    onUnlockReadOnly,
    onRetryRead
  }: Props = $props();
</script>

{#if conflict}
  <div class="editor-conflict" role="alert">
    <span>{conflict}</span>
    <button type="button" class="retry" onclick={onReloadConflict}>Reload from disk</button>
    <button type="button" class="retry" onclick={onOverwriteConflict}>Overwrite</button>
  </div>
{/if}
{#if readOnly && hasPreview && !isImage}
  <div class="editor-conflict" role="status">
    <span>Outside this session's project, so it opened read-only.</span>
    <button type="button" class="retry" onclick={onUnlockReadOnly}>Edit anyway</button>
  </div>
{/if}
{#if error && hasPreview}
  <div class="editor-conflict" role="alert">
    <span>{error}</span>
    <button type="button" class="retry" onclick={onRetryRead}>Try again</button>
  </div>
{/if}

<style>
  .editor-conflict {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 12px;
    color: var(--color-danger);
    background: var(--color-surface);
    border-bottom: 1px solid var(--color-border);
  }

  .editor-conflict span { flex: 1; min-width: 0; }

  .retry {
    background: var(--color-elevated);
    border: 0;
    border-radius: 5px;
    color: var(--color-text-2);
    cursor: pointer;
    font-family: var(--font-mono);
    font-size: 12px;
    padding: 2px 7px;
  }

  .retry:hover {
    color: var(--color-text);
    background: var(--color-hover);
  }
</style>

<script lang="ts">
  /**
   * FilesConfirmDialog.svelte — `[data-occludes-chat]` confirmation dialog for Move to Trash
   * and renaming files with unsaved Code Editor edits above `#native-files-slot`.
   */
  import { Button } from '@/shared/ui/button';

  export interface FilesConfirmDialogRequest {
    kind: 'delete' | 'rename-dirty';
    path: string;
    isDirectory: boolean;
    dirty: boolean;
  }

  interface Props {
    dialog: FilesConfirmDialogRequest;
    onConfirm: () => void;
    onCancel: () => void;
  }

  let { dialog, onConfirm, onCancel }: Props = $props();
</script>

<div
  class="modal-scrim"
  role="presentation"
  data-occludes-chat
  onpointerdown={(event) => {
    if (event.target === event.currentTarget) onCancel();
  }}
>
  <div class="modal-card" role="dialog" aria-modal="true" data-occludes-chat>
    <h3>{dialog.kind === 'delete' ? 'Move to Trash?' : 'Unsaved editor changes'}</h3>
    <p class="modal-path">{dialog.path}</p>
    {#if dialog.dirty}
      <p class="modal-warning">
        This file has unsaved changes in an open editor tab. Save or discard them first to avoid losing edits.
      </p>
    {/if}
    <div class="modal-actions">
      <Button size="sm" variant="ghost" onclick={onCancel}>Cancel</Button>
      <Button
        size="sm"
        variant={dialog.kind === 'delete' ? 'destructive' : 'default'}
        onclick={onConfirm}
      >
        {dialog.kind === 'delete' ? 'Move to Trash' : 'Rename anyway'}
      </Button>
    </div>
  </div>
</div>

<style>
  .modal-scrim {
    position: fixed;
    inset: 0;
    z-index: 310;
    background: var(--color-scrim);
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
  }

  .modal-card {
    width: min(360px, 100%);
    padding: 16px;
    border-radius: var(--radius-md);
    border: 1px solid var(--color-border);
    background: var(--menu-surface);
    box-shadow: var(--shadow-lg);
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .modal-card h3 {
    margin: 0;
    font-size: 14px;
    font-weight: 600;
    color: var(--color-text);
  }

  .modal-path {
    margin: 0;
    font-family: var(--font-mono);
    font-size: 12px;
    color: var(--color-text-2);
    word-break: break-all;
  }

  .modal-warning {
    margin: 0;
    font-size: 12px;
    line-height: 1.4;
    color: var(--color-attention);
  }

  .modal-actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 4px;
  }
</style>

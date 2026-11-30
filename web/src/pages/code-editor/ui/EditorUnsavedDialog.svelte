<script lang="ts">
  /**
   * Unsaved changes confirmation dialog for closing one or all dirty editor tabs.
   * Split from `EditorPanel.svelte` to stay well under the 600-line file cap.
   */
  import * as AlertDialog from '@/shared/ui/alert-dialog';

  interface Props {
    open: boolean;
    kind: 'file' | 'all';
    busy: boolean;
    rootAvailable: boolean;
    onOpenChange: (open: boolean) => void;
    onSave: () => void;
    onDiscard: () => void;
  }

  let { open, kind, busy, rootAvailable, onOpenChange, onSave, onDiscard }: Props = $props();
</script>

<AlertDialog.Root {open} {onOpenChange}>
  <AlertDialog.Content class="animate-none!">
    <AlertDialog.Header>
      <AlertDialog.Title>Unsaved changes</AlertDialog.Title>
      <AlertDialog.Description>
        {kind === 'all'
          ? 'Some open files have unsaved drafts. Save all before closing them?'
          : 'This file has an unsaved draft. Save it before closing?'}
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel disabled={busy}>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action disabled={busy || !rootAvailable} onclick={onSave}>
        {kind === 'all' ? 'Save All' : 'Save'}
      </AlertDialog.Action>
      <AlertDialog.Action variant="destructive" disabled={busy} onclick={onDiscard}>
        {kind === 'all' ? 'Discard All' : 'Discard'}
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

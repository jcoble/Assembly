<!--
  ResourceConfirmDialog.svelte — confirmation dialog in front of destructive
  Resource Manager actions (stopping processes or reclaiming disk folders).
-->
<script lang="ts">
  import * as AlertDialog from '@/shared/ui/alert-dialog';

  interface Props {
    question: {
      title: string;
      intro: string;
      lines: string[];
      confirmLabel: string;
      cancelLabel: string;
    } | null;
    open: boolean;
    busy?: boolean;
    onCancel(): void;
    onConfirm(): void;
  }

  let { question, open, busy = false, onCancel, onConfirm }: Props = $props();

  function change(next: boolean): void {
    if (!next) onCancel();
  }
</script>

<AlertDialog.Root {open} onOpenChange={change}>
  <AlertDialog.Content
    class="rounded-lg bg-background text-foreground ring-[var(--color-border)] shadow-[var(--shadow-lg)]"
  >
    <AlertDialog.Header>
      <AlertDialog.Title class="text-[14px] leading-[1.4] font-semibold">
        {question?.title ?? ''}
      </AlertDialog.Title>
      <AlertDialog.Description class="text-[13px] leading-[1.5] text-[var(--color-text-2)]">
        {question?.intro ?? ''}
      </AlertDialog.Description>
    </AlertDialog.Header>

    <ul class="m-0 flex list-none flex-col gap-1 p-0">
      {#each question?.lines ?? [] as line, index (index)}
        <li class="flex gap-1.5 text-[13px] leading-[1.5] break-all text-[var(--color-text)]">
          <span class="text-[var(--color-bad)]" aria-hidden="true">•</span>
          <span>{line}</span>
        </li>
      {/each}
    </ul>

    <AlertDialog.Footer class="bg-transparent">
      <AlertDialog.Cancel size="sm" class="text-[13px]">
        {question?.cancelLabel ?? 'Cancel'}
      </AlertDialog.Cancel>
      <AlertDialog.Action
        size="sm"
        variant="destructive"
        class="text-[13px]"
        disabled={busy}
        onclick={onConfirm}
      >
        {busy ? 'Working…' : (question?.confirmLabel ?? 'Go ahead')}
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

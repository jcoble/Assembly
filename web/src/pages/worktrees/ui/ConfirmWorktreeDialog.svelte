<script lang="ts">
  /**
   * ConfirmWorktreeDialog.svelte — the question asked before anything about a
   * worktree changes.
   * Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/panels/worktrees/ConfirmWorktreeDialog.svelte.
   */
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Input } from '@/shared/ui/input';

  interface WorktreeQuestion {
    title: string;
    intro: string;
    lines: string[];
    confirmLabel: string;
    cancelLabel: string;
    requiresTypedName: boolean;
    destructive: boolean;
  }

  interface Props {
    question: WorktreeQuestion | null;
    folderName: string;
    open: boolean;
    onOpenChange(open: boolean): void;
    onConfirm(): void;
  }
  let { question, folderName, open, onOpenChange, onConfirm }: Props = $props();

  let typed = $state('');

  const needsName = $derived(question?.requiresTypedName === true);
  const ready = $derived(!needsName || (typed.trim() === folderName && folderName !== ''));

  function change(next: boolean): void {
    if (!next) typed = '';
    onOpenChange(next);
  }

  function confirm(): void {
    if (!ready) return;
    typed = '';
    onConfirm();
  }
</script>

<AlertDialog.Root {open} onOpenChange={change}>
  <AlertDialog.Content
    interactOutsideBehavior="close"
    escapeKeydownBehavior="close"
    class="rounded-lg bg-background text-foreground ring-[var(--color-border)]
           shadow-[var(--shadow-lg)]"
  >
    <AlertDialog.Header>
      <AlertDialog.Title class="text-[14px] leading-[1.4] font-semibold">
        {question?.title ?? ''}
      </AlertDialog.Title>
      <AlertDialog.Description class="text-[13px] leading-[1.5] text-muted-foreground">
        {question?.intro ?? ''}
      </AlertDialog.Description>
    </AlertDialog.Header>

    <ul class="m-0 flex list-none flex-col gap-1 p-0">
      {#each question?.lines ?? [] as line, index (index)}
        <li class="flex gap-1.5 text-[13px] leading-[1.5] text-foreground">
          <span
            class={question?.destructive ? 'text-[var(--color-bad)]' : 'text-muted-foreground'}
            aria-hidden="true">•</span
          >
          <span>{line}</span>
        </li>
      {/each}
    </ul>

    {#if needsName}
      <label class="flex flex-col gap-1 text-[13px] leading-[1.5] text-muted-foreground">
        Type <span class="font-medium text-foreground">{folderName}</span> to confirm.
        <Input
          class="h-8 text-[13px]"
          autocomplete="off"
          spellcheck="false"
          placeholder={folderName}
          bind:value={typed}
        />
      </label>
    {/if}

    <AlertDialog.Footer class="bg-transparent">
      <AlertDialog.Cancel size="sm" class="text-[13px]">
        {question?.cancelLabel ?? 'Cancel'}
      </AlertDialog.Cancel>
      <AlertDialog.Action
        size="sm"
        variant={question?.destructive ? 'destructive' : 'default'}
        class="text-[13px]"
        disabled={!ready}
        onclick={confirm}
      >
        {question?.confirmLabel ?? 'Go ahead'}
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

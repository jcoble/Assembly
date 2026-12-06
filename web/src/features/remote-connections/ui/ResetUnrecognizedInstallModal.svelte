<!--
  ResetUnrecognizedInstallModal.svelte — Explicit confirmation before wiping an unrecognized
  ~/assembly-host directory and reinstalling the signed Assembly remote host over SSH.
-->
<script lang="ts">
  import AlertTriangle from '@lucide/svelte/icons/alert-triangle';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    machineName: string | null;
    busy: boolean;
    onCancel: () => void;
    onConfirm: () => void;
  }

  let { machineName, busy, onCancel, onConfirm }: Props = $props();
</script>

<AlertDialog.Root
  open={machineName !== null}
  onOpenChange={(next) => {
    if (!next && !busy) onCancel();
  }}
>
  {#if machineName}
    <AlertDialog.Content
      class="z-[351] sm:max-w-[500px]"
      data-occludes-chat=""
      data-testid="reset-unrecognized-install-modal"
    >
      <AlertDialog.Header>
        <div class="flex items-center gap-2 text-amber-300">
          <AlertTriangle class="size-4 shrink-0" aria-hidden="true" />
          <AlertDialog.Title class="text-[15px]">
            Wipe <code class="font-mono">~/assembly-host</code> &amp; reinstall on {machineName}?
          </AlertDialog.Title>
        </div>
        <AlertDialog.Description class="text-[12.5px] leading-[1.45]">
          Assembly found an existing folder or unit on <strong>{machineName}</strong> that wasn't created by
          this installer. Confirming will stop and remove only:
        </AlertDialog.Description>
      </AlertDialog.Header>

      <div class="flex flex-col gap-2.5 text-[12px]">
        <ul class="border-border/70 bg-secondary/35 flex flex-col gap-1 rounded-lg border px-3 py-2 font-mono text-[11.5px] text-[var(--color-text)]">
          <li>~/assembly-host</li>
          <li>~/.config/assembly-host</li>
          <li>~/.config/systemd/user/assembly-host.service</li>
        </ul>

        <div class="rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-3 py-2 text-[11.5px] leading-[1.45] text-emerald-200">
          <strong>Guaranteed untouched:</strong> Your git repositories, <code class="font-mono">~/.ssh/config</code>,
          <code class="font-mono">~/.local/share/assembly</code>, and provider CLI chat transcripts
          (<code class="font-mono">~/.claude</code>, <code class="font-mono">~/.codex</code>,
          <code class="font-mono">~/.gemini</code>, etc.) remain intact.
        </div>

        <p class="text-[11.5px] text-[var(--color-text-3)]">
          Port safety still runs before wiping: if another program is listening on the configured port,
          Assembly will refuse without deleting any files.
        </p>
      </div>

      <AlertDialog.Footer>
        <AlertDialog.Cancel disabled={busy} onclick={onCancel}>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          disabled={busy}
          onclick={onConfirm}
          data-testid="confirm-reset-unrecognized-btn"
        >
          {#if busy}
            <WorkingSpinner size={12} />Starting reinstall…
          {:else}
            Wipe &amp; Reinstall
          {/if}
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  {/if}
</AlertDialog.Root>

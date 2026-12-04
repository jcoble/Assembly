<!--
  UpdateSafetyGuardDialog.svelte — Shared Track 2 active-session / open-terminal safety guard
  dialog (`z-[351]` over SettingsDialog) driven by `updates/applyPreview` & `updates/applyAll`.
-->
<script lang="ts">
  import ShieldAlert from '@lucide/svelte/icons/shield-alert';
  import Terminal from '@lucide/svelte/icons/terminal';
  import type { ApplyPreviewReplyDto } from '@/shared/api';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    preview: ApplyPreviewReplyDto | null;
    busy?: boolean;
    error?: string;
    onApplyWaitIdle: () => void;
    onApplyIdleOnly: () => void;
    onCloseTerminalsAndApply: () => void;
    onCancel: () => void;
  }

  let {
    preview,
    busy = false,
    error = '',
    onApplyWaitIdle,
    onApplyIdleOnly,
    onCloseTerminalsAndApply,
    onCancel
  }: Props = $props();

  const activeSessions = $derived(preview?.activeAgentSessions ?? []);
  const openTerminals = $derived(preview?.openTerminals ?? []);
  const idleStaged = $derived(preview?.idleStagedMachines ?? []);
  const isPtyOnly = $derived(activeSessions.length === 0 && openTerminals.length > 0);
</script>

<Dialog.Root
  open={preview !== null}
  onOpenChange={(next) => {
    if (!next && !busy) onCancel();
  }}
>
  {#if preview}
    <Dialog.Content
      class="z-[351] sm:max-w-[500px]"
      portalProps={{}}
      data-occludes-chat=""
      data-testid="update-safety-guard-dialog"
    >
      <Dialog.Header>
        <Dialog.Title>
          {preview.targetVersion ? `Update to Assembly ${preview.targetVersion}?` : 'Active work in progress'}
        </Dialog.Title>
        <Dialog.Description>
          Assembly found work that would be interrupted by restarting right now. Choose how to apply
          without losing active sessions.
        </Dialog.Description>
      </Dialog.Header>

      <div class="flex flex-col gap-2.5">
        {#if activeSessions.length > 0}
          <div class="flex flex-col gap-1.5 rounded-lg border border-amber-400/35 bg-amber-500/12 p-3">
            <div class="flex items-center gap-2 text-[12.5px] font-bold text-[var(--color-attention)]">
              <ShieldAlert class="size-4 shrink-0" aria-hidden="true" />
              <span>
                {activeSessions.length} active agent {activeSessions.length === 1 ? 'session' : 'sessions'}
              </span>
            </div>
            {#each activeSessions as session (`${session.machine}:${session.sessionId}`)}
              <div class="text-[12px] text-[var(--color-text)]">
                • <strong>{session.title}</strong> · {session.machine}
                {#if session.reason}
                  <span class="text-[var(--color-text-3)]"> ({session.reason})</span>
                {/if}
              </div>
            {/each}
          </div>
        {/if}

        {#if openTerminals.length > 0}
          <div class="border-border/70 flex flex-col gap-1.5 rounded-lg border bg-white/[0.03] p-3">
            <div class="flex items-center gap-2 text-[12.5px] font-semibold text-[var(--color-text)]">
              <Terminal class="size-4 shrink-0 text-[var(--color-text-2)]" aria-hidden="true" />
              <span>
                {openTerminals.length} open {openTerminals.length === 1 ? 'terminal' : 'terminals'}
              </span>
            </div>
            {#each openTerminals as term (`${term.machine}:${term.terminalId}`)}
              <div class="truncate text-[12px] text-[var(--color-text-2)]">
                • {term.title || term.cwd || term.terminalId} · {term.machine}
              </div>
            {/each}
          </div>
        {/if}

        {#if error}
          <p class="text-[12px] text-rose-400">{error}</p>
        {/if}
      </div>

      <Dialog.Footer class="flex-wrap gap-2">
        <Button variant="ghost" size="sm" disabled={busy} onclick={onCancel}>Cancel</Button>
        {#if idleStaged.length > 0}
          <Button
            variant="secondary"
            size="sm"
            disabled={busy}
            onclick={onApplyIdleOnly}
            data-testid="safety-update-idle-machines-btn"
          >
            Update idle machines ({idleStaged.length})
          </Button>
        {/if}
        {#if isPtyOnly}
          <Button
            variant="destructive"
            size="sm"
            disabled={busy}
            onclick={onCloseTerminalsAndApply}
            data-testid="safety-close-terminals-btn"
          >
            {#if busy}
              <WorkingSpinner size={12} />Restarting…
            {:else}
              Close terminals &amp; update
            {/if}
          </Button>
        {:else}
          <Button
            variant="default"
            size="sm"
            disabled={busy}
            onclick={onApplyWaitIdle}
            data-testid="safety-wait-idle-btn"
          >
            {#if busy}
              <WorkingSpinner size={12} />Scheduling…
            {:else}
              Wait until idle &amp; update
            {/if}
          </Button>
        {/if}
      </Dialog.Footer>
    </Dialog.Content>
  {/if}
</Dialog.Root>

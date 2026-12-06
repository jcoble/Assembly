<!--
  RemoteUninstallModal.svelte — Tier 3 confirmation dialog for removing Assembly completely from a
  remote host (`machines/uninstallRemote`). Supports Keep vs Complete Wipe, active-session/PTY
  pre-flight guard, guaranteed-safe paths notice, and dead-host SSH exit-255 local-only cleanup.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ShieldAlert from '@lucide/svelte/icons/shield-alert';
  import WifiOff from '@lucide/svelte/icons/wifi-off';
  import {
    inspectProviderUninstall,
    isSocketAbort,
    removeMachine,
    uninstallRemoteMachine,
    type UninstallInspectionDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    machineName: string | null;
    onClose: () => void;
    onCompleted?: (message: string) => void;
  }

  let { machineName, onClose, onCompleted }: Props = $props();

  const inspectScope = createAbortScope();
  const actionScope = createAbortScope();
  $effect(() =>
    untrack(() => () => {
      inspectScope.dispose();
      actionScope.dispose();
    })
  );

  let loading = $state(false);
  let inspection = $state<UninstallInspectionDto | null>(null);
  let inspectError = $state('');
  let mode = $state<'keep' | 'wipe'>('keep');
  let submitting = $state(false);
  let submitError = $state('');
  let sshUnreachable = $state(false);

  const blockingSessions = $derived(inspection?.blockingSessions ?? []);
  const openTerminalsCount = $derived(inspection?.openTerminalsCount ?? 0);
  const hasActiveWork = $derived(blockingSessions.length > 0 || openTerminalsCount > 0);

  $effect(() => {
    const target = machineName;
    untrack(() => {
      inspection = null;
      inspectError = '';
      submitError = '';
      sshUnreachable = false;
      mode = 'keep';
      submitting = false;
      if (!target) {
        inspectScope.next();
        return;
      }
      void loadInspection(target);
    });
  });

  function looksUnreachable(error: unknown): boolean {
    const summary = presentError(error).summary.toLowerCase();
    return (
      summary.includes('255') ||
      summary.includes('unreachable') ||
      summary.includes('connection refused') ||
      summary.includes('timed out') ||
      summary.includes('could not resolve')
    );
  }

  async function loadInspection(target: string): Promise<void> {
    const signal = inspectScope.next();
    loading = true;
    try {
      const res = await inspectProviderUninstall(
        { scope: 'remote_host', machine: target },
        { signal }
      );
      if (signal.aborted) return;
      inspection = res;
      if (res.sshUnreachable) {
        sshUnreachable = true;
      }
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      if (looksUnreachable(error)) {
        sshUnreachable = true;
      } else {
        inspectError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  async function handleUninstallRemote(): Promise<void> {
    if (!machineName || submitting) return;
    const target = machineName;
    const deleteRemote = mode === 'wipe';
    const signal = actionScope.next();
    submitting = true;
    submitError = '';
    try {
      const reply = await uninstallRemoteMachine(
        {
          name: target,
          deleteRemoteData: deleteRemote,
          purgeLocalCache: deleteRemote,
          stopActiveSessions: hasActiveWork
        },
        { signal }
      );
      if (signal.aborted) return;
      if (reply.sshUnreachable || reply.errorCode === 'ssh_unreachable') {
        sshUnreachable = true;
        submitError =
          reply.errorDetail || `Could not reach ${target} over SSH (host unreachable).`;
        return;
      }
      if (!reply.uninstalled) {
        submitError = reply.errorDetail || `Couldn't uninstall Assembly from ${target}.`;
        return;
      }
      const preserved = reply.preservedHistoryCount ?? 0;
      const summary = deleteRemote
        ? `Uninstalled Assembly and wiped remote data on ${target}.`
        : preserved > 0
          ? `Uninstalled Assembly from ${target} and kept ${preserved} archived ${preserved === 1 ? 'chat' : 'chats'}.`
          : `Uninstalled Assembly from ${target} while keeping remote data and archived chats.`;
      onCompleted?.(summary);
      onClose();
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      if (looksUnreachable(error)) {
        sshUnreachable = true;
      }
      submitError = presentError(error).summary;
    } finally {
      if (!signal.aborted) submitting = false;
    }
  }

  async function handleRemoveFromListOnly(): Promise<void> {
    if (!machineName || submitting) return;
    const target = machineName;
    const signal = actionScope.next();
    submitting = true;
    submitError = '';
    try {
      await removeMachine(target, { signal });
      if (signal.aborted) return;
      onCompleted?.(`Removed ${target} from Assembly list only. Remote machine was untouched.`);
      onClose();
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        submitError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) submitting = false;
    }
  }
</script>

<Dialog.Root
  open={machineName !== null}
  onOpenChange={(next) => {
    if (!next && !submitting) onClose();
  }}
>
  {#if machineName}
    <Dialog.Content
      class="z-[351] sm:max-w-[520px]"
      portalProps={{}}
      data-occludes-chat=""
      data-testid="remote-uninstall-modal"
    >
      <Dialog.Header>
        <Dialog.Title>Uninstall Assembly from {machineName}?</Dialog.Title>
        <Dialog.Description>
          Stops Assembly's background service on {machineName} and removes the remote host binary.
        </Dialog.Description>
      </Dialog.Header>

      {#if loading}
        <div class="flex items-center gap-2 py-4 text-[12.5px] text-[var(--color-text-2)]">
          <WorkingSpinner size={13} />Checking {machineName} status and active work…
        </div>
      {:else}
        <div class="flex flex-col gap-3">
          {#if sshUnreachable}
            <div class="flex flex-col gap-2 rounded-lg border border-amber-400/35 bg-amber-500/12 p-3 text-[12px]">
              <div class="flex items-center gap-2 font-bold text-[var(--color-attention)]">
                <WifiOff class="size-4 shrink-0" aria-hidden="true" />
                <span>{machineName} is unreachable over SSH</span>
              </div>
              <p class="text-[var(--color-text-2)]">
                Assembly couldn't connect to {machineName} to uninstall remote files. You can still
                remove it from Assembly's local list now without modifying the remote host.
              </p>
              <div class="flex justify-end">
                <Button
                  variant="secondary"
                  size="sm"
                  disabled={submitting}
                  onclick={() => void handleRemoveFromListOnly()}
                  data-testid="remove-unreachable-remote-btn"
                >
                  Remove from Assembly list only
                </Button>
              </div>
            </div>
          {/if}

          {#if inspectError}
            <p class="text-[12px] text-amber-300">{inspectError}</p>
          {/if}

          <div class="border-border/70 flex flex-col gap-2 rounded-lg border bg-white/[0.03] p-3">
            <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
              Data &amp; archived chats
            </span>
            <label class="flex cursor-pointer items-start gap-2.5 text-[12.5px]">
              <input
                type="radio"
                name="t3-remote-mode"
                class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
                checked={mode === 'keep'}
                onchange={() => (mode = 'keep')}
              />
              <div class="flex flex-col gap-0.5">
                <span class="font-semibold text-[var(--color-text)]">
                  Keep remote data &amp; archived chats (Recommended)
                </span>
                <span class="text-[11.5px] text-[var(--color-text-2)]">
                  Stops the remote Assembly host service and forgets this machine locally, while
                  preserving archived transcripts and state on {machineName}.
                </span>
              </div>
            </label>
            <label class="flex cursor-pointer items-start gap-2.5 text-[12.5px]">
              <input
                type="radio"
                name="t3-remote-mode"
                class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
                checked={mode === 'wipe'}
                onchange={() => (mode = 'wipe')}
              />
              <div class="flex flex-col gap-0.5">
                <span class="font-semibold text-rose-300">
                  Complete wipe (delete Assembly remote data &amp; local cache)
                </span>
                <span class="text-[11.5px] text-[var(--color-text-2)]">
                  Deletes Assembly's remote host folder and local remote cache for {machineName}.
                </span>
              </div>
            </label>
          </div>

          <div class="rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-3 py-2 text-[11.5px] text-emerald-200">
            <strong>Guaranteed untouched:</strong> Provider CLI chat transcripts (<code class="font-mono">~/.claude</code>, <code class="font-mono">~/.codex</code>, etc.), git repositories, <code class="font-mono">~/.ssh/config</code>, and shared terminal CLIs remain intact.
          </div>

          {#if hasActiveWork}
            <div class="flex flex-col gap-1.5 rounded-lg border border-amber-400/35 bg-amber-500/12 p-3">
              <div class="flex items-center gap-2 text-[12.5px] font-bold text-[var(--color-attention)]">
                <ShieldAlert class="size-4 shrink-0" aria-hidden="true" />
                <span>
                  Active work running on {machineName}
                </span>
              </div>
              {#each blockingSessions as session (session.sessionId)}
                <div class="text-[12px] text-[var(--color-text)]">
                  • <strong>{session.title}</strong> · {session.kind}
                </div>
              {/each}
              {#if openTerminalsCount > 0}
                <div class="text-[12px] text-[var(--color-text)]">
                  • {openTerminalsCount} open remote {openTerminalsCount === 1 ? 'terminal' : 'terminals'}
                </div>
              {/if}
            </div>
          {/if}

          {#if submitError}
            <p class="text-[12px] text-rose-400">{submitError}</p>
          {/if}
        </div>
      {/if}

      <Dialog.Footer>
        <Button variant="secondary" size="sm" disabled={submitting} onclick={onClose}>Cancel</Button>
        <Button
          variant="destructive"
          size="sm"
          disabled={loading || submitting}
          onclick={() => void handleUninstallRemote()}
          data-testid="confirm-remote-uninstall-btn"
        >
          {#if submitting}
            <WorkingSpinner size={12} />Uninstalling…
          {:else if hasActiveWork}
            Stop work &amp; uninstall
          {:else}
            Uninstall Assembly
          {/if}
        </Button>
      </Dialog.Footer>
    </Dialog.Content>
  {/if}
</Dialog.Root>

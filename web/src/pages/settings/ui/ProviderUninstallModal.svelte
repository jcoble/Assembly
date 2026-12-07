<!--
  ProviderUninstallModal.svelte — Tier 1/2 Uninstall confirmation dialog with pre-flight
  active-session inspection, 2-component split (adapter-only vs both, with accurate shared-bundle
  wording), pre-existing CLI protection, and token-only sign-out checkbox.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ShieldAlert from '@lucide/svelte/icons/shield-alert';
  import { providerOpsStore } from '@/entities/provider';
  import { isSocketAbort, type UninstallInspectionDto } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    buildProviderUninstallPayload,
    findPreexistingCliHosts
  } from '../model/providerUninstallPayload';
  import type { UnifiedProviderEntry, UnifiedProviderHost } from '../model/unifiedProviders';

  export interface ProviderUninstallRequest {
    entry: UnifiedProviderEntry;
    scope: 'provider_machine' | 'provider_all';
    host: UnifiedProviderHost | null;
  }

  interface Props {
    request: ProviderUninstallRequest | null;
    onClose: () => void;
  }

  let { request, onClose }: Props = $props();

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
  let componentChoice = $state<'adapter_only' | 'both'>('adapter_only');
  let removePreexistingCli = $state(false);
  let wipeAuth = $state(false);
  let submitting = $state(false);
  let submitError = $state('');

  const targetLabel = $derived(
    request?.scope === 'provider_all' ? 'all machines' : (request?.host?.label ?? providerOpsStore.localMachineLabel)
  );
  const has2Components = $derived(
    Boolean(inspection?.hasExternalAdapter ?? request?.entry.hasExternalAdapter)
  );
  const shellName = $derived(
    inspection?.shellCommandName ?? request?.entry.cliBinaryName ?? request?.entry.id ?? 'cli'
  );
  const keptFilesNote = $derived(
    inspection?.keptConfigNote ?? request?.entry.keptConfigNote ?? 'provider config & chat history'
  );
  const preexistingHosts = $derived(
    findPreexistingCliHosts(
      inspection?.affectedMachines,
      request?.host ? [request.host] : (request?.entry.hosts ?? null)
    )
  );
  const preexistingCliSummary = $derived(
    preexistingHosts.length === 1
      ? `${preexistingHosts[0].manager} CLI (${preexistingHosts[0].cliPath ?? shellName})${request?.scope === 'provider_all' ? ` on ${preexistingHosts[0].label}` : ''}`
      : preexistingHosts
          .map((h) => `${h.label}: ${h.manager} (${h.cliPath ?? shellName})`)
          .join(', ')
  );
  const showPreexistingOptIn = $derived(
    preexistingHosts.length > 0 && (!has2Components || componentChoice === 'both')
  );
  const blockingSessions = $derived(inspection?.blockingSessions ?? []);
  const hasNonStoppableBlockers = $derived(
    blockingSessions.some((s) => s.kind !== 'turn' && s.kind !== 'helper')
  );

  $effect(() => {
    const req = request;
    untrack(() => {
      inspection = null;
      inspectError = '';
      submitError = '';
      componentChoice = req?.entry.hasExternalAdapter ? 'adapter_only' : 'both';
      removePreexistingCli = false;
      wipeAuth = false;
      submitting = false;
      if (!req) {
        inspectScope.next();
        return;
      }
      void loadInspection(req);
    });
  });

  async function loadInspection(req: ProviderUninstallRequest): Promise<void> {
    const signal = inspectScope.next();
    loading = true;
    try {
      const res = await providerOpsStore.inspectUninstall(
        {
          scope: req.scope,
          machine: req.host?.machineName,
          provider: req.entry.id
        },
        { signal }
      );
      if (!signal.aborted) {
        inspection = res;
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        inspectError = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  async function handleConfirmUninstall(): Promise<void> {
    if (!request || submitting) return;
    const signal = actionScope.next();
    submitting = true;
    submitError = '';
    try {
      await providerOpsStore.uninstall(
        buildProviderUninstallPayload({
          scope: request.scope,
          machineName: request.host?.machineName,
          providerId: request.entry.id,
          has2Components,
          componentChoice,
          showPreexistingOptIn,
          removePreexistingCli,
          wipeAuth,
          hasBlockingSessions: blockingSessions.length > 0
        }),
        { signal }
      );
      if (!signal.aborted) onClose();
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
  open={request !== null}
  onOpenChange={(next) => {
    if (!next && !submitting) onClose();
  }}
>
  {#if request}
    <Dialog.Content
      class="z-[351] sm:max-w-[500px]"
      portalProps={{}}
      data-occludes-chat=""
      data-testid="provider-uninstall-modal"
    >
      <Dialog.Header>
        <Dialog.Title>
          Uninstall {request.entry.name} from {targetLabel}?
        </Dialog.Title>
        <Dialog.Description>
          Removes Assembly's integration{request.scope === 'provider_all' ? ' across all connected machines' : ` on ${targetLabel}`}. Your chat transcripts and git repos are never deleted.
        </Dialog.Description>
      </Dialog.Header>

      {#if loading}
        <div class="flex items-center gap-2 py-4 text-[12.5px] text-[var(--color-text-2)]">
          <WorkingSpinner size={13} />Checking active sessions and installed components…
        </div>
      {:else}
        <div class="flex flex-col gap-3">
          {#if inspectError}
            <p class="text-[12px] text-amber-300">{inspectError}</p>
          {/if}

          {#if has2Components}
            <div class="border-border/70 flex flex-col gap-2 rounded-lg border bg-white/[0.03] p-3">
              <span class="text-[11px] font-semibold tracking-wide text-[var(--color-text-3)] uppercase">
                What to remove
              </span>
              <label class="flex cursor-pointer items-start gap-2.5 text-[12.5px]">
                <input
                  type="radio"
                  name="t12-comp"
                  class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
                  checked={componentChoice === 'adapter_only'}
                  onchange={() => (componentChoice = 'adapter_only')}
                />
                <div class="flex flex-col gap-0.5">
                  <span class="font-semibold text-[var(--color-text)]">
                    Remove Assembly integration only, keep CLI for terminal
                  </span>
                  <span class="text-[11.5px] text-[var(--color-text-2)]">
                    Removes {request.entry.name} from Assembly (and cleans up unused integration files when no other provider shares them); keeps <code class="font-mono">{shellName}</code> working in your shell.
                  </span>
                </div>
              </label>
              <label class="flex cursor-pointer items-start gap-2.5 text-[12.5px]">
                <input
                  type="radio"
                  name="t12-comp"
                  class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
                  checked={componentChoice === 'both'}
                  onchange={() => (componentChoice = 'both')}
                />
                <div class="flex flex-col gap-0.5">
                  <span class="font-semibold text-[var(--color-text)]">
                    Remove both Assembly integration and {request.entry.name} CLI
                  </span>
                  <span class="text-[11.5px] text-[var(--color-text-2)]">
                    Uninstalls on {targetLabel}; won't auto-reinstall on {targetLabel} when syncing.
                  </span>
                </div>
              </label>
            </div>
          {/if}

          {#if preexistingHosts.length > 0 && has2Components && componentChoice === 'adapter_only'}
            <div class="rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-3 py-2 text-[11.5px] text-emerald-200">
              Pre-existing {preexistingCliSummary} is protected and stays untouched for terminal use.
            </div>
          {/if}

          {#if showPreexistingOptIn}
            <label class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-amber-400/30 bg-amber-500/10 p-3 text-[12.5px]">
              <input
                type="checkbox"
                class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
                bind:checked={removePreexistingCli}
              />
              <div class="flex flex-col gap-0.5">
                <span class="font-semibold text-[var(--color-attention)]">
                  Also uninstall pre-existing {preexistingCliSummary}
                </span>
                <span class="text-[11.5px] text-[var(--color-text-2)]">
                  Installed outside Assembly — unchecked by default so your external terminal workflow isn't removed unexpectedly.
                </span>
              </div>
            </label>
          {/if}

          {#if request.scope === 'provider_all' && inspection?.offlineMachines && inspection.offlineMachines.length > 0}
            <div class="border-border/70 rounded-lg border bg-white/[0.03] px-3 py-2 text-[11.5px] text-[var(--color-text-2)]">
              Offline ({inspection.offlineMachines.join(', ')}) — auto-sync is turned off so {request.entry.name} won't reinstall when reconnected.
            </div>
          {/if}

          <label class="border-border/70 flex cursor-pointer items-start gap-2.5 rounded-lg border bg-white/[0.02] px-3 py-2.5 text-[12.5px]">
            <input
              type="checkbox"
              class="accent-[var(--color-accent)] mt-0.5 size-3.5 shrink-0"
              bind:checked={wipeAuth}
            />
            <div class="flex flex-col gap-0.5">
              <span class="font-medium text-[var(--color-text)]">Also sign out on {targetLabel}</span>
              <span class="text-[11.5px] text-[var(--color-text-2)]">
                Deletes auth token only — keeps {keptFilesNote}.
              </span>
            </div>
          </label>

          {#if blockingSessions.length > 0}
            <div class="flex flex-col gap-1.5 rounded-lg border border-amber-400/35 bg-amber-500/12 p-3">
              <div class="flex items-center gap-2 text-[12.5px] font-bold text-[var(--color-attention)]">
                <ShieldAlert class="size-4 shrink-0" aria-hidden="true" />
                <span>
                  {blockingSessions.length} active {blockingSessions.length === 1 ? 'session' : 'sessions'} running
                </span>
              </div>
              {#each blockingSessions as session (session.sessionId)}
                <div class="text-[12px] text-[var(--color-text)]">
                  • <strong>{session.title}</strong> · {session.kind}
                </div>
              {/each}
              {#if hasNonStoppableBlockers}
                <p class="text-[11.5px] text-[var(--color-text-2)]">
                  Wait for active sign-in, workflow, or provider operations to finish (or cancel them) before uninstalling.
                </p>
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
          disabled={loading || submitting || hasNonStoppableBlockers}
          onclick={() => void handleConfirmUninstall()}
          data-testid="confirm-provider-uninstall-btn"
        >
          {#if submitting}
            <WorkingSpinner size={12} />Uninstalling…
          {:else if hasNonStoppableBlockers}
            Wait for active operations
          {:else if blockingSessions.length > 0}
            Stop {blockingSessions.length === 1 ? 'session' : 'sessions'} &amp; uninstall
          {:else}
            Uninstall
          {/if}
        </Button>
      </Dialog.Footer>
    </Dialog.Content>
  {/if}
</Dialog.Root>

<!--
  ProviderSignInPanel.svelte — Reusable 1-click in-app provider sign-in surface.
  Auto-checks lazily (0% idle CPU when cached), runs the backend's recommended default
  sign-in method in 1 click, and tucks alternate methods under "Other sign-in options".
  Zero timers, zero raw Promises, zero provider-name branches.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Check from '@lucide/svelte/icons/check';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Copy from '@lucide/svelte/icons/copy';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import LogIn from '@lucide/svelte/icons/log-in';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import X from '@lucide/svelte/icons/x';
  import { providerDirectoryStore } from '@/entities/provider';
  import {
    acknowledgeProviderUrl,
    fetchProviderChallenge,
    isSocketAbort,
    submitProviderCode,
    type ProviderChallengeDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { openExternalUrl } from '@/shared/native-host';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    defaultSignInMethodId,
    formatProviderProblem,
    formatSignInOperationState,
    runnableSignInMethods,
    type ProviderSignInTarget
  } from '../model/providerSignInTypes';

  interface Props {
    target: ProviderSignInTarget;
    /** Lazily checks once on mount if no cached probe exists yet (defaults to true). */
    autoCheck?: boolean;
    /** Shows a manual Re-check button (tucked into Advanced / Power Drawer only). */
    showRecheck?: boolean;
    /** Fired once per sign-in operation that transitions to `signed_in`. */
    onSignedIn?: () => void;
  }

  let { target, autoCheck = true, showRecheck = false, onSignedIn }: Props = $props();

  const commandScope = createAbortScope();
  const challengeScope = createAbortScope();
  const inputScope = createAbortScope();

  let selectedMethodId = $state<string | null>(null);
  let showOtherMethods = $state(false);
  let retainedOperationId = $state<string | null>(null);
  let busyCommand = $state<'check' | 'start' | 'cancel' | null>(null);
  let challenge = $state<ProviderChallengeDto | null>(null);
  let openedChallengeKey = $state<string | null>(null);
  let copiedChallengeKey = $state<string | null>(null);
  let openingLink = $state(false);
  let codeValue = $state('');
  let submittingCode = $state(false);
  let errorMessage = $state('');
  let announcedOperationId = $state<string | null>(null);

  const targetKey = $derived(
    `${target.machine}::${target.providerTargetId}::${target.accountContext}`
  );

  const record = $derived.by(() => {
    const list = providerDirectoryStore.forMachine(target.machine);
    return (
      list.find((entry) => entry.entityId === target.providerTargetId) ??
      list.find(
        (entry) =>
          entry.id === target.provider && (entry.accountContext ?? '') === target.accountContext
      ) ??
      null
    );
  });

  const operation = $derived(
    providerDirectoryStore.operationFor(
      target.machine,
      target.provider,
      target.accountContext,
      retainedOperationId
    )
  );

  const active = $derived(Boolean(operation?.active));
  const methods = $derived(runnableSignInMethods(record?.methods ?? []));
  const recommendedMethodId = $derived(defaultSignInMethodId(methods, null));
  const effectiveMethodId = $derived(selectedMethodId ?? recommendedMethodId);
  const selectedMethod = $derived(
    methods.find((method) => method.methodId === effectiveMethodId) ?? null
  );
  const checking = $derived(busyCommand === 'check' || record?.authState === 'checking');
  const isSignedIn = $derived(
    record?.authState === 'signed_in' ||
      record?.authState === 'signedIn' ||
      operation?.state === 'signed_in'
  );
  const challengeKey = $derived(
    challenge ? `${challenge.operationId}:${challenge.generation}` : null
  );

  const statusTone = $derived.by((): 'good' | 'attention' | 'bad' | 'neutral' => {
    if (operation?.active) return 'neutral';
    if (isSignedIn) return 'good';
    if (operation?.state === 'failed' || operation?.state === 'expired') return 'bad';
    switch (record?.authState) {
      case 'needs_sign_in':
      case 'needsSignIn':
        return 'attention';
      case 'could_not_check':
      case 'unsupported':
        return 'bad';
      default:
        return 'neutral';
    }
  });

  const statusLabel = $derived.by(() => {
    if (operation?.active) return formatSignInOperationState(operation.state);
    if (isSignedIn) return 'Signed in';
    if (record?.authState === 'needs_sign_in' || record?.authState === 'needsSignIn') {
      return 'Needs sign-in';
    }
    if (checking) return 'Checking status…';
    if (record?.authState === 'unverified') return 'Ready';
    if (record?.authState === 'could_not_check' || record?.authState === 'unsupported') {
      return 'Needs attention';
    }
    return 'Ready to sign in';
  });

  const operationNote = $derived.by(() => {
    if (!operation || operation.active) return '';
    if (operation.reason) return formatProviderProblem(operation.reason);
    if (operation.state === 'signed_in') return '';
    return formatSignInOperationState(operation.state);
  });

  // Reset transient state when switching targets.
  $effect(() => {
    void targetKey;
    untrack(() => {
      void commandScope.next();
      void challengeScope.next();
      void inputScope.next();
      selectedMethodId = null;
      showOtherMethods = false;
      retainedOperationId = null;
      busyCommand = null;
      challenge = null;
      openedChallengeKey = null;
      copiedChallengeKey = null;
      openingLink = false;
      codeValue = '';
      submittingCode = false;
      errorMessage = '';
      announcedOperationId = null;
    });
  });

  // Keep watching this machine's providers Engine stream while mounted.
  $effect(() => {
    const machine = target.machine;
    if (!machine) return;
    return untrack(() => providerDirectoryStore.watchMachine(machine));
  });

  // Zero-CPU lazy auto-check: runs at most once when no cached Engine probe exists yet.
  $effect(() => {
    if (!autoCheck || !target.machine || !target.providerTargetId) return;
    const currentRecord = record;
    if (currentRecord && (currentRecord.checkedMs !== null || currentRecord.authState === 'checking')) {
      return;
    }
    untrack(() => {
      void providerDirectoryStore.ensureChecked({
        entityId: target.providerTargetId,
        machine: target.machine,
        record: currentRecord
      });
    });
  });

  // Auto-expand alternate options only if a sign-in attempt failed and alternatives exist.
  $effect(() => {
    if (
      methods.length > 1 &&
      operation &&
      !operation.active &&
      (operation.state === 'failed' || operation.state === 'expired')
    ) {
      showOtherMethods = true;
    }
  });

  // Reactively fetch ephemeral challenge whenever the active operation updates on the stream.
  $effect(() => {
    const op = operation;
    const machine = target.machine;
    if (!op || !op.active) {
      untrack(() => {
        void challengeScope.next();
        challenge = null;
        openedChallengeKey = null;
        copiedChallengeKey = null;
        codeValue = '';
      });
      return;
    }
    const opId = op.id;
    const opVersion = op.version;
    const opState = op.state;
    untrack(() => {
      void opVersion;
      void opState;
      void loadChallenge(opId, machine);
    });
  });

  // Notify parent once when an operation completes as signed_in.
  $effect(() => {
    const op = operation;
    if (!op || op.state !== 'signed_in') return;
    if (announcedOperationId === op.id) return;
    announcedOperationId = op.id;
    untrack(() => {
      onSignedIn?.();
    });
  });

  $effect(() =>
    untrack(() => () => {
      commandScope.dispose();
      challengeScope.dispose();
      inputScope.dispose();
    })
  );

  async function loadChallenge(operationId: string, machine: string): Promise<void> {
    const signal = challengeScope.next();
    try {
      const next = await fetchProviderChallenge({ operationId, machine }, { signal });
      if (signal.aborted) return;
      if (
        next &&
        challenge &&
        (next.operationId !== challenge.operationId || next.generation !== challenge.generation)
      ) {
        codeValue = '';
        openedChallengeKey = null;
        copiedChallengeKey = null;
      }
      challenge = next;
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      errorMessage = presentError(error).summary;
    }
  }

  async function handleRecheck(): Promise<void> {
    if (busyCommand !== null || active) return;
    const signal = commandScope.next();
    busyCommand = 'check';
    errorMessage = '';
    try {
      const res = await providerDirectoryStore.checkProvider({
        entityId: target.providerTargetId,
        machine: target.machine,
        expectedVersion: record?.version ?? 0,
        signal
      });
      if (!signal.aborted && !res.applied && res.error) {
        errorMessage = formatProviderProblem(res.error);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyCommand === 'check') busyCommand = null;
    }
  }

  async function handleStartSignIn(overrideMethodId: string | null | undefined = undefined): Promise<void> {
    if (busyCommand !== null || active) return;
    const methodId = overrideMethodId !== undefined ? overrideMethodId : effectiveMethodId;
    const signal = commandScope.next();
    busyCommand = 'start';
    errorMessage = '';
    try {
      const { operationId, result } = await providerDirectoryStore.startSignIn({
        machine: target.machine,
        provider: target.provider,
        accountContext: target.accountContext,
        methodId: methodId ?? null,
        signal
      });
      if (signal.aborted) return;
      if (result.applied) {
        retainedOperationId = operationId;
        challenge = null;
        openedChallengeKey = null;
        codeValue = '';
      } else {
        errorMessage = formatProviderProblem(result.error ?? 'failed');
        if (methods.length > 1) showOtherMethods = true;
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyCommand === 'start') busyCommand = null;
    }
  }

  async function handleCancelSignIn(): Promise<void> {
    if (!operation || !operation.active || busyCommand !== null) return;
    const signal = commandScope.next();
    busyCommand = 'cancel';
    errorMessage = '';
    try {
      const res = await providerDirectoryStore.cancelSignIn({
        machine: target.machine,
        operationId: operation.id,
        expectedVersion: operation.version,
        signal
      });
      if (!signal.aborted && !res.applied && res.error) {
        errorMessage = formatProviderProblem(res.error);
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyCommand === 'cancel') busyCommand = null;
    }
  }

  async function handleOpenLink(): Promise<void> {
    const current = challenge;
    if (!current?.link || openingLink) return;
    const key = `${current.operationId}:${current.generation}`;
    const signal = inputScope.next();
    openingLink = true;
    errorMessage = '';
    try {
      openExternalUrl(current.link);
      await acknowledgeProviderUrl(
        {
          operationId: current.operationId,
          expectedGeneration: current.generation,
          originalUrl: current.link,
          machine: target.machine
        },
        { signal }
      );
      if (!signal.aborted) {
        openedChallengeKey = key;
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      openingLink = false;
    }
  }

  async function handleCopyLink(): Promise<void> {
    if (!challenge?.link || typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(challenge.link);
      copiedChallengeKey = challengeKey;
    } catch {
      // Clipboard may be unavailable outside secure contexts.
    }
  }

  async function handleSubmitCode(): Promise<void> {
    const current = challenge;
    const trimmed = codeValue.trim();
    if (!current || !trimmed || submittingCode) return;
    const signal = inputScope.next();
    submittingCode = true;
    errorMessage = '';
    try {
      await submitProviderCode(
        {
          operationId: current.operationId,
          expectedGeneration: current.generation,
          code: trimmed,
          machine: target.machine
        },
        { signal }
      );
      if (!signal.aborted) {
        codeValue = '';
      }
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      submittingCode = false;
    }
  }
</script>

<div class="flex flex-col gap-3" data-testid="provider-sign-in-panel">
  <div class="flex flex-wrap items-center justify-between gap-2">
    <div class="flex items-center gap-2">
      <Chip tone={statusTone} class="text-[12px]">
        {#if checking || active}
          <WorkingSpinner size={11} />
        {/if}
        {statusLabel}
      </Chip>
      {#if operationNote && operationNote !== statusLabel}
        <span class="text-[12px] text-[var(--color-text-3)]">{operationNote}</span>
      {/if}
    </div>

    <div class="flex items-center gap-2">
      {#if showRecheck}
        <Button
          variant="ghost"
          size="sm"
          disabled={busyCommand !== null || active || checking}
          onclick={() => void handleRecheck()}
        >
          {#if checking}
            <WorkingSpinner size={12} />Checking…
          {:else}
            <RefreshCw class="size-3.5" aria-hidden="true" />Re-check
          {/if}
        </Button>
      {/if}

      {#if active}
        <Button
          variant="secondary"
          size="sm"
          disabled={busyCommand !== null}
          onclick={() => void handleCancelSignIn()}
        >
          <X class="size-3.5" aria-hidden="true" />Cancel
        </Button>
      {:else}
        <Button
          variant="default"
          size="sm"
          disabled={busyCommand !== null}
          onclick={() => void handleStartSignIn()}
        >
          {#if busyCommand === 'start'}
            <WorkingSpinner size={12} />Starting…
          {:else}
            <LogIn class="size-3.5" aria-hidden="true" />
            {isSignedIn ? 'Sign in again' : `Sign in with ${target.providerName}`}
          {/if}
        </Button>
      {/if}
    </div>
  </div>

  {#if !active && methods.length > 1}
    <div class="flex flex-col gap-2">
      <button
        type="button"
        class="inline-flex w-fit items-center gap-1 text-[12px] text-[var(--color-text-3)] transition-colors hover:text-[var(--color-text)]"
        aria-expanded={showOtherMethods}
        onclick={() => (showOtherMethods = !showOtherMethods)}
      >
        {#if showOtherMethods}
          <ChevronDown class="size-3.5" aria-hidden="true" />
        {:else}
          <ChevronRight class="size-3.5" aria-hidden="true" />
        {/if}
        <span>
          Other sign-in options
          {#if selectedMethod}
            <span class="text-[var(--color-text-2)]">· {selectedMethod.name}</span>
          {/if}
        </span>
      </button>

      {#if showOtherMethods}
        <div class="flex flex-wrap gap-1.5 pl-4">
          {#each methods as method (method.methodId)}
            <Button
              variant={effectiveMethodId === method.methodId ? 'default' : 'secondary'}
              size="sm"
              disabled={active || busyCommand !== null}
              onclick={() => {
                selectedMethodId = method.methodId;
              }}
            >
              {method.name}
            </Button>
          {/each}
        </div>
      {/if}
    </div>
  {/if}

  {#if record?.reason && !active}
    <p class="text-[12px] text-[var(--color-text-2)]">{formatProviderProblem(record.reason)}</p>
  {/if}

  {#if active && challenge}
    <div class="border-border/70 bg-secondary/40 flex flex-col gap-2.5 rounded-lg border p-3">
      {#if challenge.link}
        <div class="flex flex-col gap-1.5">
          <div class="flex flex-wrap items-center gap-2">
            <Button
              variant="default"
              size="sm"
              disabled={openingLink}
              onclick={() => void handleOpenLink()}
            >
              <ExternalLink class="size-3.5" aria-hidden="true" />
              {openedChallengeKey === challengeKey ? 'Open browser again' : 'Continue in browser'}
            </Button>
            <Button variant="ghost" size="sm" onclick={() => void handleCopyLink()}>
              {#if copiedChallengeKey === challengeKey}
                <Check class="size-3.5" aria-hidden="true" />Copied
              {:else}
                <Copy class="size-3.5" aria-hidden="true" />Copy link
              {/if}
            </Button>
          </div>
          <p class="text-[12px] text-[var(--color-text-2)]">
            {openedChallengeKey === challengeKey
              ? 'Finish signing in in your browser — Assembly will update automatically once approved.'
              : 'Your browser will open to complete sign-in securely with your subscription.'}
          </p>
        </div>
      {/if}

      {#if challenge.wantsCode}
        <form
          class="flex flex-col gap-1.5"
          onsubmit={(event) => {
            event.preventDefault();
            void handleSubmitCode();
          }}
        >
          <label for="provider-signin-code" class="text-[12px] font-medium">
            Paste verification code
          </label>
          <div class="flex items-center gap-2">
            <Input
              id="provider-signin-code"
              type="password"
              bind:value={codeValue}
              placeholder="Paste code from browser…"
              disabled={submittingCode}
              class="h-8 flex-1 font-mono text-[12px]"
            />
            <Button type="submit" size="sm" disabled={submittingCode || !codeValue.trim()}>
              {#if submittingCode}
                <WorkingSpinner size={12} />Submitting…
              {:else}
                Submit
              {/if}
            </Button>
          </div>
        </form>
      {/if}

      {#if challenge.terminalId && !challenge.link && !challenge.wantsCode}
        <p class="flex items-center gap-2 text-[12px] text-[var(--color-text-2)]">
          <WorkingSpinner size={12} />Preparing sign-in…
        </p>
      {/if}
    </div>
  {:else if active}
    <p class="flex items-center gap-2 text-[12px] text-[var(--color-text-2)]">
      <WorkingSpinner size={12} />
      {formatSignInOperationState(operation?.state)}
    </p>
  {/if}

  {#if errorMessage}
    <p class="text-destructive text-[12px]">{errorMessage}</p>
  {/if}
</div>

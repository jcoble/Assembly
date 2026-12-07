<!--
  ProviderSignInPanel.svelte — Reusable 1-click in-app provider sign-in surface.
  Supports optional `autoStart` (modal 1-click entry landing directly on challenge/code),
  remote SSH drop detection & reconnect recovery, zero timers, and zero provider-name branches.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import LogIn from '@lucide/svelte/icons/log-in';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import WifiOff from '@lucide/svelte/icons/wifi-off';
  import X from '@lucide/svelte/icons/x';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { providerDirectoryStore } from '@/entities/provider';
  import {
    connectMachine,
    fetchProviderChallenge,
    isSocketAbort,
    socketConnectionStore,
    type ProviderChallengeDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    defaultSignInMethodId,
    formatProviderProblem,
    formatSignInOperationState,
    runnableSignInMethods,
    type ProviderSignInTarget
  } from '../model/providerSignInTypes';
  import ProviderSignInChallenge from './ProviderSignInChallenge.svelte';

  interface Props {
    target: ProviderSignInTarget;
    /** Lazily checks once on mount if no cached probe exists yet (defaults to true). */
    autoCheck?: boolean;
    /** Automatically triggers `startSignIn` once when `needs_sign_in` is ready (never after user Cancel). */
    autoStart?: boolean;
    /** Shows a manual Re-check button (tucked into Advanced / Power Drawer only). */
    showRecheck?: boolean;
    /** Fired once per sign-in operation that transitions to `signed_in`. */
    onSignedIn?: () => void;
  }

  let {
    target,
    autoCheck = true,
    autoStart = false,
    showRecheck = false,
    onSignedIn
  }: Props = $props();

  const commandScope = createAbortScope();
  const challengeScope = createAbortScope();

  let selectedMethodId = $state<string | null>(null);
  let showOtherMethods = $state(false);
  let retainedOperationId = $state<string | null>(null);
  let busyCommand = $state<'check' | 'start' | 'cancel' | 'reconnect' | null>(null);
  let challenge = $state<ProviderChallengeDto | null>(null);
  let errorMessage = $state('');
  let announcedOperationId = $state<string | null>(null);
  let autoStartedTargetKey = $state<string | null>(null);
  let userCancelledTargetKey = $state<string | null>(null);

  const targetKey = $derived(
    `${target.machine}::${target.providerTargetId}::${target.accountContext}`
  );

  const isRemoteTarget = $derived(
    Boolean(target.machine) &&
      target.machine !== 'local' &&
      target.machine !== socketConnectionStore.localEngineMachine
  );
  const remoteMachine = $derived(
    isRemoteTarget
      ? (machineDirectoryStore.list.find(
          (m) => !m.local && (m.engine === target.machine || m.name === target.machine)
        ) ?? null)
      : null
  );
  const remoteDisconnected = $derived(Boolean(remoteMachine && !isMachineConnected(remoteMachine)));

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
  const recommendedMethodId = $derived(defaultSignInMethodId(methods, null, isRemoteTarget));
  const effectiveMethodId = $derived(selectedMethodId ?? recommendedMethodId);
  const selectedMethod = $derived(
    methods.find((method) => method.methodId === effectiveMethodId) ?? null
  );
  const hasDeviceMethod = $derived(
    methods.some((method) => method.methodId.toLowerCase().includes('device'))
  );
  const localBrowserHint = $derived.by(() => {
    if (isRemoteTarget || !active || challenge || operation?.state === 'finishing') return '';
    if (selectedMethod?.kind === 'terminal') return '';
    if (selectedMethod?.methodId.toLowerCase().includes('device')) return '';
    return hasDeviceMethod
      ? 'Complete sign-in in the browser window that opened, or switch to Device Code.'
      : 'Complete sign-in in the browser window that opened.';
  });
  const checking = $derived(busyCommand === 'check' || record?.authState === 'checking');
  const isSignedIn = $derived(
    record?.authState === 'signed_in' ||
      record?.authState === 'signedIn' ||
      operation?.state === 'signed_in'
  );

  const statusTone = $derived.by((): 'good' | 'attention' | 'bad' | 'neutral' => {
    if (remoteDisconnected) return 'bad';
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
    if (remoteDisconnected) return 'Connection lost';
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

  $effect(() => {
    void targetKey;
    untrack(() => {
      void commandScope.next();
      void challengeScope.next();
      selectedMethodId = null;
      showOtherMethods = false;
      retainedOperationId = null;
      busyCommand = null;
      challenge = null;
      errorMessage = '';
      announcedOperationId = null;
      autoStartedTargetKey = null;
      userCancelledTargetKey = null;
    });
  });

  $effect(() => {
    const machine = target.machine;
    if (!machine) return;
    return untrack(() => providerDirectoryStore.watchMachine(machine));
  });

  $effect(() => {
    if (!autoCheck || !target.machine || !target.providerTargetId || remoteDisconnected) return;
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

  // Guarded 1-click autoStart: triggers once when needs_sign_in is confirmed & never loops on cancel/fail.
  $effect(() => {
    if (!autoStart || remoteDisconnected || active || busyCommand !== null) return;
    if (autoStartedTargetKey === targetKey || userCancelledTargetKey === targetKey) return;
    if (isSignedIn || checking) return;
    const state = record?.authState;
    const readyToStart =
      state === 'needs_sign_in' ||
      state === 'needsSignIn' ||
      (state === 'unverified' && record?.checkedMs !== null);
    if (!readyToStart) return;
    untrack(() => {
      autoStartedTargetKey = targetKey;
      void handleStartSignIn();
    });
  });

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

  $effect(() => {
    const op = operation;
    const machine = target.machine;
    if (!op || !op.active) {
      untrack(() => {
        void challengeScope.next();
        challenge = null;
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
    })
  );

  async function loadChallenge(operationId: string, machine: string): Promise<void> {
    const signal = challengeScope.next();
    try {
      const next = await fetchProviderChallenge({ operationId, machine }, { signal });
      if (!signal.aborted) challenge = next;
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
    const implicitRemoteNonDevice =
      overrideMethodId === undefined &&
      !selectedMethodId &&
      isRemoteTarget &&
      recommendedMethodId !== null &&
      !recommendedMethodId.toLowerCase().includes('device');
    const methodId =
      overrideMethodId !== undefined
        ? overrideMethodId
        : implicitRemoteNonDevice
          ? null
          : effectiveMethodId;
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
    userCancelledTargetKey = targetKey;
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

  async function handleReconnectAndRetry(): Promise<void> {
    if (!remoteMachine || busyCommand !== null) return;
    const signal = commandScope.next();
    busyCommand = 'reconnect';
    errorMessage = '';
    try {
      await connectMachine(remoteMachine.name, { signal });
      if (signal.aborted) return;
      busyCommand = null;
      await handleStartSignIn();
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (busyCommand === 'reconnect') busyCommand = null;
    }
  }
</script>

<div class="flex flex-col gap-3" data-testid="provider-sign-in-panel">
  {#if remoteDisconnected}
    <div class="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-400/35 bg-amber-500/12 px-3 py-2 text-[12px]">
      <div class="flex items-center gap-2 text-[var(--color-attention)]">
        <WifiOff class="size-4 shrink-0" aria-hidden="true" />
        <span>Connection to {target.machineLabel} lost</span>
      </div>
      <Button
        variant="default"
        size="xs"
        disabled={busyCommand !== null}
        onclick={() => void handleReconnectAndRetry()}
      >
        {#if busyCommand === 'reconnect'}
          <WorkingSpinner size={11} />Reconnecting…
        {:else}
          Reconnect &amp; retry
        {/if}
      </Button>
    </div>
  {/if}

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
          disabled={busyCommand !== null || active || checking || remoteDisconnected}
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
          disabled={busyCommand !== null || remoteDisconnected}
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

  <ProviderSignInChallenge
    machine={target.machine}
    {active}
    {challenge}
    operationStateLabel={formatSignInOperationState(operation?.state)}
    {localBrowserHint}
    onError={(msg) => (errorMessage = msg)}
  />

  {#if errorMessage}
    <p class="text-destructive text-[12px]">{errorMessage}</p>
  {/if}
</div>

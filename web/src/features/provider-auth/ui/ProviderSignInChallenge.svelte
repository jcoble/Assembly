<!--
  ProviderSignInChallenge.svelte — Ephemeral challenge surface (browser OAuth link, verification code
  submission, or terminal fallback) inside `ProviderSignInPanel`. Owns link open/copy & code submit.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import Check from '@lucide/svelte/icons/check';
  import Copy from '@lucide/svelte/icons/copy';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import {
    SocketCallError,
    acknowledgeProviderUrl,
    isSocketAbort,
    submitProviderCode,
    type ProviderChallengeDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { openExternalUrl } from '@/shared/native-host';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { parseChallengeMessage } from '../model/providerSignInTypes';

  interface Props {
    machine: string;
    active: boolean;
    challenge: ProviderChallengeDto | null;
    operationStateLabel: string;
    localBrowserHint?: string;
    onError: (message: string) => void;
  }

  let {
    machine,
    active,
    challenge,
    operationStateLabel,
    localBrowserHint = '',
    onError
  }: Props = $props();

  const inputScope = createAbortScope();
  $effect(() => untrack(() => () => inputScope.dispose()));

  let openedChallengeKey = $state<string | null>(null);
  let acknowledgedChallengeKey = $state<string | null>(null);
  let copiedChallengeKey = $state<string | null>(null);
  let copiedCodeKey = $state<string | null>(null);
  let openingLink = $state(false);
  let codeValue = $state('');
  let submittingCode = $state(false);

  const challengeKey = $derived(
    challenge ? `${challenge.operationId}:${challenge.generation}` : null
  );
  const parsedMessage = $derived(parseChallengeMessage(challenge?.message, challenge?.link));

  $effect(() => {
    void challengeKey;
    untrack(() => {
      codeValue = '';
      if (!challengeKey) {
        openedChallengeKey = null;
        acknowledgedChallengeKey = null;
        copiedChallengeKey = null;
        copiedCodeKey = null;
        openingLink = false;
        submittingCode = false;
      }
    });
  });

  async function handleOpenLink(): Promise<void> {
    const current = challenge;
    if (!current?.link || openingLink) return;
    const key = `${current.operationId}:${current.generation}`;
    onError('');
    openExternalUrl(current.link);
    // Terminal challenges (wantsCode=true) wait for pasted code input rather than URL consent;
    // URL-consent challenges must only be acknowledged once per generation so "Open browser again" stays clean.
    if (current.wantsCode || acknowledgedChallengeKey === key) {
      openedChallengeKey = key;
      return;
    }
    const signal = inputScope.next();
    openingLink = true;
    try {
      await acknowledgeProviderUrl(
        {
          operationId: current.operationId,
          expectedGeneration: current.generation,
          originalUrl: current.link,
          machine
        },
        { signal }
      );
      if (!signal.aborted) {
        acknowledgedChallengeKey = key;
        openedChallengeKey = key;
      }
    } catch (error) {
      if (error instanceof SocketCallError && error.code === 'challenge_consumed') {
        acknowledgedChallengeKey = key;
        openedChallengeKey = key;
      } else if (!signal.aborted && !isSocketAbort(error)) {
        onError(presentError(error).summary);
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

  async function handleCopyCode(): Promise<void> {
    const code = parsedMessage?.code;
    if (!code || typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(code);
      copiedCodeKey = challengeKey;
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
    onError('');
    try {
      await submitProviderCode(
        {
          operationId: current.operationId,
          expectedGeneration: current.generation,
          code: trimmed,
          machine
        },
        { signal }
      );
      if (!signal.aborted) codeValue = '';
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        onError(presentError(error).summary);
      }
    } finally {
      submittingCode = false;
    }
  }
</script>

{#if active && challenge}
  <div class="border-border/70 bg-secondary/40 flex flex-col gap-2.5 rounded-lg border p-3">
    {#if parsedMessage}
      <div class="flex flex-col gap-1.5">
        <p class="text-[12px] text-[var(--color-text-2)]">{parsedMessage.text}</p>
        {#if parsedMessage.code}
          <div class="border-border/70 bg-background/80 flex items-center justify-between gap-2 rounded-md border px-2.5 py-1.5">
            <code
              class="select-all font-mono text-[15px] font-semibold tracking-wider text-[var(--color-text)]"
              data-testid="provider-signin-device-code"
            >
              {parsedMessage.code}
            </code>
            <Button variant="secondary" size="xs" onclick={() => void handleCopyCode()}>
              {#if copiedCodeKey === challengeKey}
                <Check class="size-3.5" aria-hidden="true" />Copied
              {:else}
                <Copy class="size-3.5" aria-hidden="true" />Copy code
              {/if}
            </Button>
          </div>
        {/if}
      </div>
    {/if}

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
          {#if openedChallengeKey === challengeKey}
            {challenge.wantsCode
              ? 'Complete sign-in in your browser, then paste the verification code below.'
              : 'Finish signing in in your browser — Assembly will update automatically once approved.'}
          {:else}
            Your browser will open to complete sign-in securely with your subscription.
          {/if}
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
  <div class="flex flex-col gap-1">
    <p class="flex items-center gap-2 text-[12px] text-[var(--color-text-2)]">
      <WorkingSpinner size={12} />
      {operationStateLabel}
    </p>
    {#if localBrowserHint}
      <p class="text-[12px] text-[var(--color-text-3)]">{localBrowserHint}</p>
    {/if}
  </div>
{/if}

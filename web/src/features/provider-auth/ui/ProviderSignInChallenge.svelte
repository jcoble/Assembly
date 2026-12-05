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

  interface Props {
    machine: string;
    active: boolean;
    challenge: ProviderChallengeDto | null;
    operationStateLabel: string;
    onError: (message: string) => void;
  }

  let { machine, active, challenge, operationStateLabel, onError }: Props = $props();

  const inputScope = createAbortScope();
  $effect(() => untrack(() => () => inputScope.dispose()));

  let openedChallengeKey = $state<string | null>(null);
  let copiedChallengeKey = $state<string | null>(null);
  let openingLink = $state(false);
  let codeValue = $state('');
  let submittingCode = $state(false);

  const challengeKey = $derived(
    challenge ? `${challenge.operationId}:${challenge.generation}` : null
  );

  $effect(() => {
    void challengeKey;
    untrack(() => {
      codeValue = '';
      if (!challengeKey) {
        openedChallengeKey = null;
        copiedChallengeKey = null;
        openingLink = false;
        submittingCode = false;
      }
    });
  });

  async function handleOpenLink(): Promise<void> {
    const current = challenge;
    if (!current?.link || openingLink) return;
    const key = `${current.operationId}:${current.generation}`;
    const signal = inputScope.next();
    openingLink = true;
    onError('');
    try {
      openExternalUrl(current.link);
      await acknowledgeProviderUrl(
        {
          operationId: current.operationId,
          expectedGeneration: current.generation,
          originalUrl: current.link,
          machine
        },
        { signal }
      );
      if (!signal.aborted) openedChallengeKey = key;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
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
    {operationStateLabel}
  </p>
{/if}

<script lang="ts">
  import Check from '@lucide/svelte/icons/check';
  import Copy from '@lucide/svelte/icons/copy';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import GitPullRequest from '@lucide/svelte/icons/git-pull-request';
  import { untrack } from 'svelte';
  import { Button } from '@/shared/ui/button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { githubAuthStore } from '../model/githubAuthStore.svelte';

  interface Props {
    compact?: boolean;
    title?: string;
    description?: string;
  }

  let {
    compact = false,
    title = 'Sign in to GitHub',
    description = 'Connect your GitHub account to view, review, create, and merge pull requests across local and remote workspaces.'
  }: Props = $props();

  $effect(() => untrack(() => githubAuthStore.acquire()));
</script>

<div
  class={compact
    ? 'mt-1.5 flex flex-col gap-2 rounded-lg border border-border bg-card p-2.5'
    : 'my-4 flex max-w-[460px] flex-col gap-3 rounded-xl border border-border bg-card p-4'}
  data-testid="github-signin-cta"
>
  <div class="flex items-start gap-2.5">
    <GitPullRequest class="mt-0.5 size-4 shrink-0 text-[var(--color-accent)]" aria-hidden="true" />
    <div class="min-w-0 flex-1">
      <p class="text-[13px] font-semibold text-foreground">{title}</p>
      <p class="mt-0.5 text-[12px] leading-[1.45] text-muted-foreground">{description}</p>
    </div>
  </div>

  {#if githubAuthStore.oauthAttempt}
    <div
      class="flex flex-col gap-2 rounded-md border border-border bg-muted/40 p-2.5"
      data-testid="github-oauth-waiting"
    >
      <p class="flex items-center gap-2 text-[12px] text-muted-foreground">
        <WorkingSpinner size={12} />
        <span>
          {githubAuthStore.codeCopied
            ? 'Enter this code on GitHub in your browser (copied to clipboard):'
            : 'Enter this code on GitHub in your browser to finish signing in:'}
        </span>
      </p>
      <div class="flex flex-wrap items-center gap-2">
        <code
          class="rounded-md border border-border bg-background px-2.5 py-1 font-mono text-[14px] font-semibold tracking-widest text-foreground select-all"
          data-testid="github-device-code"
        >
          {githubAuthStore.oauthAttempt.userCode}
        </code>
        <Button
          size="sm"
          variant="secondary"
          onclick={() => void githubAuthStore.copyCode()}
          data-testid="github-copy-code"
        >
          {#if githubAuthStore.codeCopied}
            <Check class="size-3.5" aria-hidden="true" />
            Copied
          {:else}
            <Copy class="size-3.5" aria-hidden="true" />
            Copy code
          {/if}
        </Button>
      </div>
      <div class="flex flex-wrap items-center gap-1.5">
        <Button
          size="sm"
          variant="secondary"
          disabled={githubAuthStore.busy}
          onclick={() => githubAuthStore.openAuthorizationAgain()}
          data-testid="github-open-again"
        >
          Open GitHub again
          <ExternalLink class="size-3.5" aria-hidden="true" />
        </Button>
        <Button
          size="sm"
          variant="ghost"
          disabled={githubAuthStore.busy}
          onclick={() => void githubAuthStore.cancelSignIn()}
          data-testid="github-cancel"
        >
          Cancel
        </Button>
      </div>
    </div>
  {:else}
    <div class="flex items-center gap-2">
      <Button
        size="sm"
        disabled={githubAuthStore.busy}
        onclick={() => void githubAuthStore.beginSignIn()}
        data-testid="github-signin-button"
      >
        {#if githubAuthStore.busy}
          <WorkingSpinner size={12} />
          Connecting…
        {:else}
          Sign in to GitHub
          <ExternalLink class="size-3.5" aria-hidden="true" />
        {/if}
      </Button>
    </div>
  {/if}

  {#if githubAuthStore.error}
    <p
      class="rounded-md bg-[var(--color-bad-bg)] px-2.5 py-1.5 text-[12px] text-[var(--color-bad)]"
      role="alert"
      data-testid="github-signin-error"
    >
      {githubAuthStore.error}
    </p>
  {/if}
</div>

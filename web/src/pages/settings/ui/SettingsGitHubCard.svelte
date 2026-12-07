<script lang="ts">
  import Check from '@lucide/svelte/icons/check';
  import Copy from '@lucide/svelte/icons/copy';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import GitPullRequest from '@lucide/svelte/icons/git-pull-request';
  import LogOut from '@lucide/svelte/icons/log-out';
  import { untrack } from 'svelte';
  import { githubAuthStore } from '@/features/github-auth';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  $effect(() => untrack(() => githubAuthStore.acquire()));
</script>

<div class="flex flex-col gap-3 p-4" data-testid="settings-github-card">
  <div class="flex items-center justify-between gap-4">
    <div class="flex min-w-0 items-center gap-2.5">
      <GitPullRequest class="size-4 shrink-0 text-[var(--color-accent)]" aria-hidden="true" />
      <div class="flex min-w-0 flex-col gap-0.5">
        <div class="flex items-center gap-2">
          <span class="text-[13px] font-medium text-foreground">GitHub</span>
          {#if githubAuthStore.connected}
            <Chip tone="good">Connected</Chip>
          {:else if githubAuthStore.unauthorized}
            <Chip tone="bad">Reconnect needed</Chip>
          {/if}
        </div>
        {#if githubAuthStore.connected}
          <span class="truncate text-[12px] text-muted-foreground" data-testid="settings-github-login">
            Signed in as <span class="font-mono text-foreground">@{githubAuthStore.login}</span>. Used for local and remote pull requests.
          </span>
        {:else}
          <span class="text-[12px] text-muted-foreground">
            Sign in with GitHub to view, review, create, and merge pull requests across local and remote workspaces without installing the GitHub CLI.
          </span>
        {/if}
      </div>
    </div>

    <div class="flex shrink-0 items-center gap-2">
      {#if githubAuthStore.connected}
        <Button
          size="sm"
          variant="ghost"
          disabled={githubAuthStore.busy}
          onclick={() => void githubAuthStore.signOut()}
          data-testid="settings-github-signout"
        >
          {#if githubAuthStore.busy}
            <WorkingSpinner size={12} />
            Signing out…
          {:else}
            <LogOut class="size-3.5" aria-hidden="true" />
            Sign out
          {/if}
        </Button>
      {:else if !githubAuthStore.oauthAttempt}
        <Button
          size="sm"
          disabled={githubAuthStore.busy}
          onclick={() => void githubAuthStore.beginSignIn()}
          data-testid="settings-github-connect"
        >
          {#if githubAuthStore.busy}
            <WorkingSpinner size={12} />
            Connecting…
          {:else}
            Connect GitHub
            <ExternalLink class="size-3.5" aria-hidden="true" />
          {/if}
        </Button>
      {/if}
    </div>
  </div>

  {#if githubAuthStore.oauthAttempt}
    <div
      class="flex flex-col gap-2.5 rounded-lg border border-border bg-muted/40 px-3 py-2.5"
      data-testid="settings-github-waiting"
    >
      <p class="flex items-center gap-2 text-[12px] text-muted-foreground">
        <WorkingSpinner size={12} />
        <span>
          {githubAuthStore.codeCopied
            ? 'Enter this code on GitHub in your browser (copied to clipboard):'
            : 'Enter this code on GitHub in your browser:'}
        </span>
      </p>
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <code
            class="rounded-md border border-border bg-background px-2.5 py-1 font-mono text-[14px] font-semibold tracking-widest text-foreground select-all"
            data-testid="settings-github-device-code"
          >
            {githubAuthStore.oauthAttempt.userCode}
          </code>
          <Button
            size="sm"
            variant="secondary"
            onclick={() => void githubAuthStore.copyCode()}
            data-testid="settings-github-copy-code"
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
        <div class="flex items-center gap-1.5">
          <Button
            size="sm"
            variant="secondary"
            disabled={githubAuthStore.busy}
            onclick={() => githubAuthStore.openAuthorizationAgain()}
            data-testid="settings-github-open-again"
          >
            Open GitHub again
            <ExternalLink class="size-3.5" aria-hidden="true" />
          </Button>
          <Button
            size="sm"
            variant="ghost"
            disabled={githubAuthStore.busy}
            onclick={() => void githubAuthStore.cancelSignIn()}
            data-testid="settings-github-cancel"
          >
            Cancel
          </Button>
        </div>
      </div>
    </div>
  {/if}

  {#if githubAuthStore.error}
    <p
      class="rounded-md bg-[var(--color-bad-bg)] px-3 py-2 text-[12px] text-[var(--color-bad)]"
      role="alert"
      data-testid="settings-github-error"
    >
      {githubAuthStore.error}
    </p>
  {/if}
</div>

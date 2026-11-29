<script lang="ts">
  import ExternalLink from '@lucide/svelte/icons/external-link';

  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type { ActiveNotionOAuthAttempt } from '../model/notionOAuthModel';
  import type { NotionTaskSettings } from '../model/notionTasksModel';

  interface Props {
    settings: NotionTaskSettings | null;
    saving: boolean;
    dataSourceId: string;
    token: string;
    oauthAttempt: ActiveNotionOAuthAttempt | null;
    oauthClaimCode: string;
    onConnectWorkspace: () => void;
    onClaimOAuth: () => void;
    onCancelOAuth: () => void;
    onOpenUrl: (url: string) => void;
    onSaveSetup: () => void;
    onDisconnect: () => void;
  }

  let {
    settings,
    saving,
    dataSourceId = $bindable(''),
    token = $bindable(''),
    oauthAttempt,
    oauthClaimCode = $bindable(''),
    onConnectWorkspace,
    onClaimOAuth,
    onCancelOAuth,
    onOpenUrl,
    onSaveSetup,
    onDisconnect
  }: Props = $props();
</script>

<div class="mx-2 mb-3 grid gap-2 rounded-lg border border-border bg-card p-3">
  <p class="text-sm font-medium text-foreground">Notion workspace</p>
  <p class="text-xs leading-snug text-muted-foreground">
    Sign in through your default browser, choose the pages Assembly can read, then return here.
  </p>

  {#if oauthAttempt}
    <div class="grid gap-2 rounded-md border border-border bg-muted/50 p-2.5">
      <p class="text-xs leading-snug text-muted-foreground">
        Finish authorization in your browser, then paste the claim code below.
      </p>
      <div class="flex items-center gap-1.5">
        <Button
          size="sm"
          variant="secondary"
          disabled={saving}
          onclick={() => onOpenUrl(oauthAttempt.authorizationUrl)}
        >
          Open browser again <ExternalLink class="size-3.5" />
        </Button>
        <Button size="sm" variant="ghost" disabled={saving} onclick={onCancelOAuth}>Cancel</Button>
      </div>
      <Input
        bind:value={oauthClaimCode}
        placeholder="Paste Notion claim code"
        aria-label="Notion claim code"
      />
      <div class="flex justify-end">
        <Button
          size="sm"
          disabled={saving || !oauthClaimCode.trim()}
          onclick={onClaimOAuth}
        >
          {#if saving}<WorkingSpinner size={12} />Connecting…{:else}Finish connecting{/if}
        </Button>
      </div>
    </div>
  {:else}
    <Button disabled={saving} onclick={onConnectWorkspace}>
      {saving ? 'Waiting for Notion…' : 'Connect Notion'}
      {#if !saving}<ExternalLink class="size-3.5" />{/if}
    </Button>
  {/if}

  <details class="block text-xs text-muted-foreground">
    <summary class="cursor-pointer select-none py-1">Developer token setup</summary>
    <div class="grid gap-2 pt-1">
      <p class="leading-snug">
        For local development only. Production users will not need a token or data source ID.
      </p>
      <Button
        variant="secondary"
        onclick={() =>
          onOpenUrl('https://developers.notion.com/guides/get-started/personal-access-tokens#create-a-pat')}
      >
        Open developer token setup <ExternalLink class="size-3.5" />
      </Button>
      <Input
        bind:value={token}
        type="password"
        placeholder={settings?.hasToken ? 'Token already stored' : 'Paste developer token'}
        aria-label="Notion developer token"
      />
      <Input
        bind:value={dataSourceId}
        placeholder="Optional data source ID"
        aria-label="Notion data source ID"
      />
      <div class="flex justify-end gap-2">
        {#if settings?.hasToken}
          <Button variant="ghost" disabled={saving} onclick={onDisconnect}>Disconnect</Button>
        {/if}
        <Button
          disabled={saving || (!settings?.hasToken && !token.trim())}
          onclick={onSaveSetup}
        >
          {#if saving}<WorkingSpinner size={14} />Connecting…{:else}Connect developer token{/if}
        </Button>
      </div>
    </div>
  </details>
</div>

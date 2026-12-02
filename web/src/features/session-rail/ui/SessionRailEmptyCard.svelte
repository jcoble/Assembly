<!--
  SessionRailEmptyCard.svelte — Actionable empty-state CTA card inside the left Sessions Rail:
  routes to Settings → Providers when 0 providers are ready, or launches a new thread once ready.
-->
<script lang="ts">
  import { providerDirectoryStore } from '@/entities/provider';
  import { workbenchNavigationStore } from '@/shared/routing';

  interface Props {
    railAgentsCount: number;
    onNewSession: () => void;
  }

  let { railAgentsCount, onNewSession }: Props = $props();

  const hasReadyProvider = $derived.by(() => {
    if (railAgentsCount > 0) return true;
    const disabled = providerDirectoryStore.disabledIds;
    if (
      providerDirectoryStore.list.some(
        (r) =>
          !disabled.has(r.id) &&
          (r.authState === 'signed_in' || r.authState === 'signedIn')
      )
    ) {
      return true;
    }
    return Object.values(providerDirectoryStore.agentsByMachine).some((agents) =>
      agents.some((a) => !disabled.has(a.id) && Boolean(a.isApiKey) && a.hasKey !== false)
    );
  });
</script>

<div
  class="border-border/70 bg-secondary/25 mx-1.5 my-2 flex flex-col gap-2 rounded-lg border p-3"
  data-testid="rail-empty-action-card"
>
  {#if hasReadyProvider}
    <p class="text-[12px] font-medium text-[var(--color-text-2)]">No conversations yet.</p>
    <button type="button" class="action-btn" onclick={onNewSession}>
      + Start a thread
    </button>
  {:else}
    <p class="text-[12px] font-medium text-[var(--color-text-2)]">
      Connect an AI provider to start chatting.
    </p>
    <button
      type="button"
      class="action-btn"
      onclick={() => workbenchNavigationStore.openFullFrame('settings', 'plugins')}
    >
      Set up a provider
    </button>
  {/if}
</div>

<style>
  .action-btn {
    width: 100%;
    height: 28px;
    border-radius: var(--radius-sm);
    border: 1px solid var(--color-border);
    background: var(--color-elevated);
    color: var(--color-text);
    font-size: 11.5px;
    font-weight: 500;
    cursor: pointer;
  }

  .action-btn:hover {
    background: var(--color-selected);
  }
</style>

<script lang="ts">
  /**
   * AssistanceHost.svelte — floats an active Assistance proposal card above the
   * workbench with `data-occludes-chat`, `.dismiss-backdrop`, and `Escape`
   * dismissal.
   */
  import {
    assistanceState,
    clearAssistance,
    setAssistanceError
  } from '../model/assistanceStore.svelte.ts';
  import type { AssistanceProposal as AssistanceProposalType } from '../model/assistanceTypes.ts';
  import AssistanceProposal from './AssistanceProposal.svelte';

  interface Props {
    proposal?: AssistanceProposalType | null;
    onApply?: (selectedPatchIds: string[]) => void;
    onRetry?: () => void;
  }

  let { proposal = null, onApply, onRetry }: Props = $props();

  const activeProposal = $derived(proposal ?? assistanceState.proposal);

  function applySelected(selectedPatchIds: string[]): void {
    if (onApply) onApply(selectedPatchIds);
    else setAssistanceError('No typed surface adapter is connected yet');
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if ((activeProposal || assistanceState.error) && event.key === 'Escape') {
      event.stopPropagation();
      clearAssistance();
    }
  }}
/>

{#if activeProposal}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      clearAssistance();
    }}
  ></div>
  <aside
    class="assistance-host"
    data-occludes-chat
    data-testid="assistance-host"
    aria-label="Assistance"
  >
    <AssistanceProposal
      proposal={activeProposal}
      onApply={applySelected}
      onDismiss={clearAssistance}
      onRetry={() => onRetry?.()}
      onContinue={clearAssistance}
    />
  </aside>
{:else if assistanceState.error}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      clearAssistance();
    }}
  ></div>
  <aside
    class="assistance-host"
    data-occludes-chat
    data-testid="assistance-host"
    aria-label="Assistance error"
  >
    <section class="assistance-error-card" role="alert">
      <p>{assistanceState.error}</p>
      <button type="button" onclick={clearAssistance}>Dismiss</button>
    </section>
  </aside>
{/if}

<style>
  .assistance-host {
    position: fixed;
    right: calc(44px + 16px);
    bottom: calc(28px + 16px);
    z-index: 95;
    display: grid;
    justify-items: end;
    gap: 0.5rem;
    pointer-events: none;
  }

  .assistance-host :global(button),
  .assistance-host :global(section) {
    pointer-events: auto;
  }

  .assistance-error-card {
    display: flex;
    align-items: center;
    gap: 12px;
    max-width: min(420px, calc(100vw - 32px));
    padding: 10px 12px;
    border: 1px solid var(--color-border);
    border-radius: 10px;
    background: var(--color-surface);
    color: var(--color-bad);
    box-shadow: var(--shadow-md);
    font-size: 12.5px;
  }

  .assistance-error-card p {
    margin: 0;
  }

  .assistance-error-card button {
    border: 0;
    border-radius: 5px;
    padding: 4px 8px;
    background: var(--color-elevated);
    color: var(--color-text);
    font: inherit;
    cursor: pointer;
  }
</style>

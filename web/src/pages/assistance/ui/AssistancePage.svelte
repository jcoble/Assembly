<script lang="ts">
  /**
   * AssistancePage.svelte — FSD page root mounting `AssistanceHost`.
   */
  import type { AssistanceProposal } from '../model/assistanceTypes.ts';
  import AssistanceHost from './AssistanceHost.svelte';

  interface Props {
    proposal?: AssistanceProposal | null;
    onApply?: (selectedPatchIds: string[]) => void;
    onRetry?: () => void;
  }

  let { proposal = null, onApply, onRetry }: Props = $props();
</script>

<AssistanceHost {proposal} {onApply} {onRetry} />

<script lang="ts">
  import { sessionInspectedTargetStore } from '@/entities/session';
  import type { WorkbenchTarget } from '@/shared/routing';
  import PullRequestWorkspace from './PullRequestWorkspace.svelte';

  interface Props {
    target?: WorkbenchTarget | null;
    prNumber?: number | null;
    prRepo?: string | null;
    prUrl?: string | null;
  }
  let { target = null, prNumber = null, prRepo = null, prUrl = null }: Props = $props();

  const activeTarget = $derived(target ?? sessionInspectedTargetStore.target);
</script>

<div class="flex h-full min-h-0 w-full flex-col">
  <PullRequestWorkspace
    showing={true}
    target={activeTarget}
    initialPrNumber={prNumber}
    initialPrRepo={prRepo}
    initialPrUrl={prUrl}
  />
</div>

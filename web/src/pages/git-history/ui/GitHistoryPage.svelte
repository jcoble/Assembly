<script lang="ts">
  import { sessionInspectedTargetStore } from '@/entities/session';
  import type { WorkbenchTarget } from '@/shared/routing';
  import GitHistoryView from './GitHistoryView.svelte';

  interface Props {
    target?: WorkbenchTarget | null;
    historyPath?: string;
  }
  let { target = null, historyPath = '' }: Props = $props();

  const activeTarget = $derived(target ?? sessionInspectedTargetStore.target);
</script>

<div class="flex h-full min-h-0 w-full flex-col">
  <GitHistoryView target={activeTarget} {historyPath} showing={true} />
</div>

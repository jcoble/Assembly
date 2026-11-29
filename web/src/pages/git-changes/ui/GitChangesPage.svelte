<script lang="ts">
  import type { DiffMode } from '@/entities/git-repository';
  import { sessionInspectedTargetStore } from '@/entities/session';
  import { GitDiffView } from '@/features/diff-viewer';
  import type { WorkbenchTarget } from '@/shared/routing';

  interface Props {
    target?: WorkbenchTarget | null;
  }
  let { target = null }: Props = $props();

  let mode = $state<DiffMode>('unified');
  const activeTarget = $derived(target ?? sessionInspectedTargetStore.target);
</script>

<div class="flex h-full min-h-0 w-full flex-col">
  <GitDiffView
    target={activeTarget}
    {mode}
    onModeChange={(next) => (mode = next)}
  />
</div>

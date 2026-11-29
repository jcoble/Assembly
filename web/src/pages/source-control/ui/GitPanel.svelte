<script lang="ts">
  import { sessionInspectedTargetStore } from '@/entities/session';
  import SourceControlPanel from './SourceControlPanel.svelte';

  interface Props {
    visible?: boolean;
  }
  let { visible = true }: Props = $props();
</script>

<SourceControlPanel {visible} target={sessionInspectedTargetStore.target} />

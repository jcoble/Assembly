<script lang="ts">
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import {
    describeOtherProjectReadOnlyReason,
    findSessionWorkingInFolder
  } from '@/features/other-project-picker';
  import SourceControlPanel from './SourceControlPanel.svelte';

  interface Props {
    visible?: boolean;
  }
  let { visible = true }: Props = $props();

  const target = $derived(sessionInspectedTargetStore.target);
  const workingSession = $derived(
    target?.kind === 'folder-view'
      ? findSessionWorkingInFolder(
          target.machine,
          target.folder,
          sessionDirectoryStore.list,
          sessionSelectionStore.selectedId
        )
      : null
  );
  const readOnlyReason = $derived(describeOtherProjectReadOnlyReason(workingSession));
</script>

<SourceControlPanel {visible} {target} {readOnlyReason} />

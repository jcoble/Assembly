<script lang="ts">
  /**
   * FileExplorerPage.svelte — FSD page root mounted in `WorkbenchRightPanel.svelte`
   * when `activeRightTab === 'file-explorer'`.
   */
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import {
    describeOtherProjectReadOnlyReason,
    findSessionWorkingInFolder
  } from '@/features/other-project-picker';
  import { fileExplorerState } from '../model/fileExplorerStore.svelte';
  import FilesPanel from './FilesPanel.svelte';

  interface Props {
    visible?: boolean;
  }
  let { visible = true }: Props = $props();

  const target = $derived(sessionInspectedTargetStore.target);
  const viewing = $derived(sessionInspectedTargetStore.folderOverride !== null);
  const workingInFolder = $derived(
    sessionInspectedTargetStore.folderOverride
      ? findSessionWorkingInFolder(
          sessionInspectedTargetStore.folderOverride.machine,
          sessionInspectedTargetStore.folderOverride.folder,
          sessionDirectoryStore.list,
          sessionSelectionStore.selectedId
        )
      : null
  );
  const readOnlyReason = $derived(describeOtherProjectReadOnlyReason(workingInFolder));
</script>

<FilesPanel
  {visible}
  {target}
  {viewing}
  {readOnlyReason}
  filterFocusRequest={fileExplorerState.filterFocusRequest}
/>

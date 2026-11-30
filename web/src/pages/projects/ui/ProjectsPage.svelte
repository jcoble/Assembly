<script lang="ts">
  import { openNativeNewSession } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import ProjectsScreen from './ProjectsScreen.svelte';

  function handleBack(): void {
    workbenchNavigationStore.openFullFrame(null);
  }

  function handleOpenProject(projectId: string): void {
    workbenchNavigationStore.openFullFrame(null);
    if (workbenchNavigationStore.secondaryExpanded) {
      workbenchNavigationStore.toggleSecondaryExpanded();
    }
    openNativeNewSession(projectId);
  }
</script>

<ProjectsScreen onBack={handleBack} onOpenProject={handleOpenProject} />

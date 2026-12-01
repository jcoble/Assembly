<script lang="ts">
  import { projectDirectoryStore } from '@/entities/project';
  import { sessionInspectedTargetStore } from '@/entities/session';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import NotionTasksPanel from './NotionTasksPanel.svelte';

  function resolveRoot(target: WorkbenchTarget | null): string {
    if (!target) return '';
    if (target.kind === 'folder-view') return target.folder;
    if (target.checkoutRoot) return target.checkoutRoot;
    if (target.projectId) {
      return projectDirectoryStore.getById(target.projectId)?.rootPath ?? '';
    }
    return '';
  }

  const root = $derived(resolveRoot(sessionInspectedTargetStore.target));
</script>

<NotionTasksPanel
  {root}
  openRequest={workbenchNavigationStore.notionTaskRequest}
  onOpenFallbackUrl={(url) => workbenchNavigationStore.openBrowser(url)}
  onRequestHandled={(seq) => workbenchNavigationStore.clearNotionTaskRequest(seq)}
/>

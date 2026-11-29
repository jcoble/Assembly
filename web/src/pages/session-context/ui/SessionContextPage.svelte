<script lang="ts">
  import { projectDirectoryStore } from '@/entities/project';
  import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
  import type { WorkbenchTarget } from '@/shared/routing';
  import SessionContextPanel from './SessionContextPanel.svelte';

  interface Props {
    visible?: boolean;
  }

  let { visible = true }: Props = $props();

  function resolveRoot(target: WorkbenchTarget | null): string {
    if (!target) return '';
    if (target.kind === 'folder-view') return target.folder;
    if (target.checkoutRoot) return target.checkoutRoot;
    if (target.projectId) {
      return projectDirectoryStore.getById(target.projectId)?.rootPath ?? '';
    }
    return '';
  }

  const selected = $derived(sessionSelectionStore.selected);
  const target = $derived(sessionInspectedTargetStore.target);
  const root = $derived(resolveRoot(target));
</script>

<SessionContextPanel
  {visible}
  {root}
  ownedId={sessionSelectionStore.selectedId}
  machine={selected?.machine ?? null}
  provider={selected?.provider ?? null}
  {target}
/>

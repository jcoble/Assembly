<script lang="ts">
  import { untrack } from 'svelte';
  import { gitPanel, gitRepositoryService, type DiffMode } from '@/entities/git-repository';
  import { sessionInspectedTargetStore } from '@/entities/session';
  import { GitDiffView } from '@/features/diff-viewer';
  import type { WorkbenchTarget } from '@/shared/routing';

  interface Props {
    target?: WorkbenchTarget | null;
    focusPath?: string;
  }
  let { target = null, focusPath = '' }: Props = $props();

  let mode = $state<DiffMode>('unified');
  const activeTarget = $derived(target ?? sessionInspectedTargetStore.target);

  function resolveRelativePath(raw: string, root: string | null | undefined): string {
    const trimmed = raw.trim();
    if (!trimmed) return '';
    if (root) {
      const cleanRoot = root.replace(/\/+$/, '');
      if (trimmed.startsWith(`${cleanRoot}/`)) {
        return trimmed.slice(cleanRoot.length + 1);
      }
    }
    const matched = gitPanel.status?.files.find(
      (file) => file.relativePath === trimmed || trimmed.endsWith(`/${file.relativePath}`)
    );
    if (matched) return matched.relativePath;
    return trimmed.replace(/^\/+/, '');
  }

  $effect(() => {
    const raw = focusPath.trim();
    const currentTarget = activeTarget;
    if (!raw) return;
    untrack(() => {
      const root =
        currentTarget?.kind === 'folder-view'
          ? currentTarget.folder
          : (currentTarget?.checkoutRoot ?? null);
      const relative = resolveRelativePath(raw, root);
      if (relative) {
        void gitRepositoryService.showStoredDiff(currentTarget, relative, 'large');
      }
    });
  });
</script>

<div class="flex h-full min-h-0 w-full flex-col">
  <GitDiffView
    target={activeTarget}
    {mode}
    onModeChange={(next) => (mode = next)}
  />
</div>

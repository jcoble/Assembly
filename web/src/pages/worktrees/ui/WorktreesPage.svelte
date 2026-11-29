<script lang="ts">
  import { untrack } from 'svelte';

  import { projectDirectoryStore } from '@/entities/project';
  import { sessionDirectoryStore, sessionInspectedTargetStore } from '@/entities/session';
  import { socketConnectionStore } from '@/shared/api';
  import { workbenchSignalsStore, type WorkbenchTarget } from '@/shared/routing';
  import {
    activateWorktrees,
    disposeWorktrees,
    refreshWorktrees
  } from '../model/worktreeManagerActions';
  import { worktreeFolderName, type WorktreeSessionInput } from '../model/worktreeManagerRows';
  import WorktreesPanel from './WorktreesPanel.svelte';

  function mapSessionState(status: string | null | undefined): WorktreeSessionInput['state'] {
    const normalized = (status ?? '').toLowerCase();
    if (normalized === 'working' || normalized === 'live' || normalized === 'running') return 'live';
    if (normalized === 'settled' || normalized === 'exited' || normalized === 'closed') {
      return 'exited';
    }
    return 'background';
  }

  function resolveRoot(target: WorkbenchTarget | null): string | null {
    if (!target) return null;
    if (target.kind === 'folder-view') return target.folder;
    if (target.checkoutRoot) return target.checkoutRoot;
    if (target.projectId) {
      return projectDirectoryStore.getById(target.projectId)?.rootPath ?? null;
    }
    return null;
  }

  function resolveProjectName(target: WorkbenchTarget | null, root: string | null): string {
    if (target?.projectId) {
      const title = projectDirectoryStore.getById(target.projectId)?.title;
      if (title) return title;
    }
    return worktreeFolderName(root);
  }

  const worktreeSessions = $derived<WorktreeSessionInput[]>(
    sessionDirectoryStore.list.map((session) => ({
      ownedId: session.id,
      title: session.title ?? 'Untitled session',
      cwd: session.checkoutRoot ?? session.root ?? '',
      projectPath: session.root ?? session.checkoutRoot ?? null,
      state: mapSessionState(session.status)
    }))
  );

  $effect(() => {
    const target = sessionInspectedTargetStore.target;
    const sessions = worktreeSessions;
    const root = resolveRoot(target);
    const projectName = resolveProjectName(target, root);
    const connected = socketConnectionStore.status === 'connected';
    if (!connected && !target) return;
    untrack(() => {
      activateWorktrees({ target, root, projectName, sessions });
    });
  });

  $effect(() => {
    const gitRev = workbenchSignalsStore.gitWorkingCopyRevision;
    if (gitRev > 0) {
      untrack(() => {
        void refreshWorktrees();
      });
    }
  });

  $effect(() =>
    untrack(() => {
      return () => {
        disposeWorktrees();
      };
    })
  );
</script>

<WorktreesPanel />

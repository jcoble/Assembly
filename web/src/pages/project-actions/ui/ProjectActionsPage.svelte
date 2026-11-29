<script lang="ts">
  import { untrack } from 'svelte';
  import { projectDirectoryStore } from '@/entities/project';
  import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { resolveProjectActionContextMachine } from '../model/projectActionMachine';
  import { projectActionsStore } from '../model/projectActionsStore.svelte';
  import RunPanel from './RunPanel.svelte';

  const target = $derived(sessionInspectedTargetStore.target);
  const selectedSession = $derived(sessionSelectionStore.selected);
  const selectedProject = $derived(
    target?.kind === 'session' && target.projectId
      ? projectDirectoryStore.getById(target.projectId)
      : null
  );

  const ownedId = $derived(
    target === null
      ? (sessionSelectionStore.selectedId ?? null)
      : target.kind === 'session'
        ? target.sessionId
        : null
  );
  const root = $derived(
    target?.kind === 'folder-view'
      ? target.folder
      : (target?.checkoutRoot ??
          selectedSession?.checkoutRoot ??
          selectedSession?.root ??
          selectedProject?.rootPath ??
          '')
  );
  const projectName = $derived(
    target?.kind === 'folder-view'
      ? ''
      : (selectedProject?.title ?? selectedSession?.project ?? '')
  );

  const machine = $derived(resolveProjectActionContextMachine(target, selectedSession));
  const projectId = $derived(target?.kind === 'session' ? target.projectId : null);

  $effect(() => {
    const activeRoot = root || null;
    const name = projectName;
    const targetMachine = machine;
    const sessionId = ownedId;
    const activeProjectId = projectId;
    untrack(() => {
      projectActionsStore.activate({
        activeRoot,
        projectName: name,
        machine: targetMachine,
        sessionId,
        projectId: activeProjectId
      });
    });
  });

  $effect(() => {
    void preferencesStore.loaded;
    void preferencesStore.values[PREFERENCE_KEYS.projectActions];
    void preferencesStore.values[PREFERENCE_KEYS.projectActionRuns];
    untrack(() => {
      projectActionsStore.syncFromPreferences();
    });
  });

  $effect(() =>
    untrack(() => () => {
      projectActionsStore.deactivate();
    })
  );
</script>

<div class="project-actions-page">
  <RunPanel visible={true} {root} {ownedId} />
</div>

<style>
  .project-actions-page {
    display: flex;
    flex-direction: column;
    flex: 1;
    width: 100%;
    height: 100%;
    min-height: 0;
  }
</style>

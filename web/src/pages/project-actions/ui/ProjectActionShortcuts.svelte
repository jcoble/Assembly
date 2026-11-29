<script lang="ts">
  /**
   * Lightweight global shortcut & preference-hydration companion for Project Actions.
   *
   * Mounted unconditionally in `WorkbenchRightPanel` so saved action shortcuts keep
   * working across every right-panel tab without keeping `RunPanel` or any terminal
   * output watches alive while Run is hidden.
   */
  import { untrack } from 'svelte';
  import { projectDirectoryStore } from '@/entities/project';
  import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { matchKeybinding } from '../model/keybindingCapture.ts';
  import type { ProjectActionDefinition } from '../model/projectActionDefinitions';
  import { resolveProjectActionContextMachine } from '../model/projectActionMachine';
  import { projectActionsStore } from '../model/projectActionsStore.svelte';

  const target = $derived(sessionInspectedTargetStore.target);
  const selectedSession = $derived(sessionSelectionStore.selected);
  const selectedProject = $derived(
    target?.kind === 'session' && target.projectId
      ? projectDirectoryStore.getById(target.projectId)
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

  const rows = $derived(projectActionsStore.rows);
  const shortcutOrder = $derived([
    ...rows.map((row) => row.definition),
    ...projectActionsStore.definitions.filter(
      (definition) => !rows.some((row) => row.definition.id === definition.id)
    )
  ]);

  const machine = $derived(resolveProjectActionContextMachine(target, selectedSession));
  const sessionId = $derived(
    target === null
      ? (sessionSelectionStore.selectedId ?? null)
      : target.kind === 'session'
        ? target.sessionId
        : null
  );
  const projectId = $derived(target?.kind === 'session' ? target.projectId : null);

  $effect(() => {
    const activeRoot = root || null;
    const name = projectName;
    const targetMachine = machine;
    const activeSessionId = sessionId;
    const activeProjectId = projectId;
    untrack(() => {
      projectActionsStore.setContext({
        activeRoot,
        projectName: name,
        machine: targetMachine,
        sessionId: activeSessionId,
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
      projectActionsStore.dispose();
    })
  );

  function isTyping(targetEl: EventTarget | null): boolean {
    if (!(targetEl instanceof HTMLElement)) return false;
    if (targetEl.isContentEditable) return true;
    const tag = targetEl.tagName;
    return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || tag === 'BUTTON';
  }

  async function runShortcutAction(definition: ProjectActionDefinition): Promise<void> {
    if (!root.trim() && definition.cwd.trim() === '') return;
    await projectActionsStore.startAction(definition.id);
    const url = (definition.previewUrl ?? '').trim();
    if (definition.openPreviewOnRun === true && url) {
      workbenchNavigationStore.openSecondaryTab('web-browser', url, { url });
    }
  }

  function onKeydown(event: KeyboardEvent): void {
    if (
      projectActionsStore.shortcutsPaused ||
      event.defaultPrevented ||
      isTyping(event.target)
    ) {
      return;
    }
    const matched = matchKeybinding(event, shortcutOrder);
    if (!matched) return;
    event.preventDefault();
    void runShortcutAction(matched);
  }
</script>

<svelte:window onkeydown={onKeydown} />

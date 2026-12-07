<script lang="ts">
  /**
   * TerminalPage.svelte — non-destructive right-panel terminal host.
   * Live `<WorkspaceTerminal>` PTYs are NEVER auto-rekeyed on `agentCwd` drift;
   * they switch only on session change, explicit `OpenAnotherProject` override, or
   * opt-in "Open shell in <agent-wt>" (`owner = view:...` locally and remotely).
   */
  import {
    agentCwdStore,
    resolveTerminalTarget,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import { preferencesStore } from '@/shared/config';
  import { folderViewId } from '@/shared/routing';
  import { applyTerminalTheme } from '../lib/ghosttyFactory';
  import WorkspaceTerminal from './WorkspaceTerminal.svelte';

  const session = $derived(sessionSelectionStore.selected);
  const target = $derived(
    resolveTerminalTarget({
      folderOverride: sessionInspectedTargetStore.folderOverride,
      explicitTerminalFolder: agentCwdStore.explicitTerminalFolderFor(session?.id ?? null),
      session,
      sessionBaseProjectRoot: agentCwdStore.sessionBaseRootFor(session?.id ?? null)
    })
  );

  const ownedId = $derived(
    target === null
      ? (sessionSelectionStore.selectedId ?? null)
      : target.kind === 'session'
        ? target.sessionId
        : folderViewId(target.projectId, target.folder)
  );

  const root = $derived(
    target?.kind === 'folder-view'
      ? target.folder
      : (target?.checkoutRoot ??
          session?.checkoutRoot ??
          session?.root ??
          '')
  );

  const terminalKey = $derived(`${ownedId ?? ''}:${root}`);

  $effect(() => {
    applyTerminalTheme(preferencesStore.theme);
  });
</script>

<div class="terminal-page">
  {#key terminalKey}
    <WorkspaceTerminal {root} {ownedId} />
  {/key}
</div>

<style>
  .terminal-page {
    display: flex;
    flex-direction: column;
    flex: 1;
    width: 100%;
    height: 100%;
    min-height: 0;
  }
</style>

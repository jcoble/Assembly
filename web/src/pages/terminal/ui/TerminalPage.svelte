<script lang="ts">
  import { sessionInspectedTargetStore, sessionSelectionStore } from '@/entities/session';
  import { preferencesStore } from '@/shared/config';
  import { applyTerminalTheme } from '../lib/ghosttyFactory';
  import WorkspaceTerminal from './WorkspaceTerminal.svelte';

  const target = $derived(sessionInspectedTargetStore.target);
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
          sessionSelectionStore.selected?.checkoutRoot ??
          sessionSelectionStore.selected?.root ??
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

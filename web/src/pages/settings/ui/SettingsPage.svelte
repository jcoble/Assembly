<script lang="ts">
  /**
   * SettingsPage.svelte — FSD page root mounted by `WorkbenchScreen.svelte` when
   * `workbenchNavigationStore.fullFrameScreen === 'settings'`.
   */
  import type { Snippet } from 'svelte';
  import { workbenchNavigationStore } from '@/shared/routing';
  import type { ProblemsLocation } from '../model/settingsStore.svelte';
  import SettingsDialog from './SettingsDialog.svelte';

  interface Props {
    initialSection?: string | null;
    onClose?: () => void;
    remoteConnections?: Snippet;
  }

  let { initialSection = null, onClose, remoteConnections }: Props = $props();

  let open = $state(true);
  let activeSection = $state('plugins');
  let query = $state('');

  $effect(() => {
    if (initialSection) {
      activeSection = initialSection === 'updates' ? 'general' : initialSection;
      query = '';
    }
  });

  function handleClose(): void {
    if (onClose) onClose();
    else workbenchNavigationStore.openFullFrame(null);
  }

  function handleProblemsLocationChange(location: ProblemsLocation): void {
    if (location === 'hidden' && workbenchNavigationStore.bottomDock === 'problems') {
      workbenchNavigationStore.toggleBottomDock('problems');
    } else if (location === 'bottom' && workbenchNavigationStore.bottomDock !== 'problems') {
      workbenchNavigationStore.toggleBottomDock('problems');
    }
  }
</script>

<SettingsDialog
  bind:open
  bind:activeSection
  bind:query
  onProblemsLocationChange={handleProblemsLocationChange}
  onClose={handleClose}
  {remoteConnections}
/>

<!--
  SettingsHost.svelte — modal/full-screen host for SettingsDialog with launch-time
  provider update check and clean abort on unmount.
-->
<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { checkForProviderUpdates } from '@/features/provider-updates';
  import { createAbortScope } from '@/shared/lib';
  import type { ProblemsLocation } from '../model/settingsStore.svelte';
  import SettingsDialog from './SettingsDialog.svelte';

  interface Props {
    onProblemsLocationChange?: (location: ProblemsLocation) => void;
    onClose?: () => void;
    remoteConnections?: Snippet;
  }
  let { onProblemsLocationChange, onClose, remoteConnections }: Props = $props();

  let dialogOpen = $state(false);
  let section = $state('appearance');
  let query = $state('');
  const updateScope = createAbortScope();

  $effect(() =>
    untrack(() => {
      void checkForProviderUpdates(updateScope.next());
      return () => {
        updateScope.dispose();
      };
    })
  );

  export function open(atSection: string | undefined = undefined): void {
    if (atSection) {
      section = atSection === 'updates' ? 'general' : atSection;
      query = '';
    }
    dialogOpen = true;
  }

  export function close(): void {
    dialogOpen = false;
    onClose?.();
  }

  export function isOpen(): boolean {
    return dialogOpen;
  }
</script>

{#if dialogOpen}
  <SettingsDialog
    bind:open={dialogOpen}
    bind:activeSection={section}
    bind:query
    {onProblemsLocationChange}
    {onClose}
    {remoteConnections}
  />
{/if}

<script lang="ts">
  /**
   * WebBrowserPage.svelte — FSD page root for `secondary.kind === 'web-browser'`.
   */
  import { sessionSelectionStore } from '@/entities/session';
  import BrowserPanel from './BrowserPanel.svelte';

  interface Props {
    initialUrl?: string;
    visible?: boolean;
  }

  let { initialUrl = '', visible = true }: Props = $props();

  const ownedId = $derived(sessionSelectionStore.selectedId);
  const root = $derived(
    sessionSelectionStore.selected?.checkoutRoot ??
      sessionSelectionStore.selected?.root ??
      ''
  );
</script>

<BrowserPanel {visible} panelOpen={true} {root} {ownedId} {initialUrl} />

<script lang="ts">
  /**
   * ResourceManagerPage.svelte — FSD page root for the Resource Manager sheet.
   */
  import ResourceManagerPanel, {
    type ResourceManagerTab
  } from './ResourceManagerPanel.svelte';

  interface Props {
    initialTab?: ResourceManagerTab;
    onClose?: () => void;
  }

  let { initialTab = 'footprint', onClose }: Props = $props();
</script>

<ResourceManagerPanel {initialTab} {onClose} />

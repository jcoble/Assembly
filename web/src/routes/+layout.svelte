<script lang="ts">
  import { AppRoot } from '@/app';
  let { children } = $props();
</script>

<AppRoot>{@render children()}</AppRoot>

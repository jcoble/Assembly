<script lang="ts">
  import X from '@lucide/svelte/icons/x';

  interface Props {
    src?: string | null;
    name: string;
  }

  let { src = null, name }: Props = $props();
  let open = $state(false);
</script>

<svelte:window
  onkeydown={(event) => {
    if (open && event.key === 'Escape') {
      event.stopPropagation();
      open = false;
    }
  }}
/>

{#if src}
  <button
    type="button"
    class="size-7 shrink-0 overflow-hidden rounded-md border border-border bg-background focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
    aria-label={`Preview ${name}`}
    onclick={() => (open = true)}
  >
    <img {src} alt={name} class="size-full object-cover" />
  </button>
{/if}

{#if open && src}
  <div
    class="dismiss-backdrop fixed inset-0 z-[300] bg-[var(--color-scrim)]"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      open = false;
    }}
  ></div>
  <div
    role="dialog"
    aria-modal="true"
    aria-label={name}
    data-occludes-chat
    class="fixed top-1/2 left-1/2 z-[301] flex max-h-[85vh] max-w-[85vw] -translate-x-1/2 -translate-y-1/2 flex-col gap-2 rounded-xl border border-border bg-popover p-3 shadow-lg"
  >
    <div class="flex items-center justify-between gap-3">
      <span class="truncate text-sm font-medium text-foreground">{name}</span>
      <button
        type="button"
        class="inline-flex size-7 items-center justify-center rounded-md text-muted-foreground hover:bg-accent hover:text-foreground"
        aria-label="Close preview"
        onclick={() => (open = false)}
      >
        <X class="size-4" />
      </button>
    </div>
    <img {src} alt={name} class="max-h-[75vh] max-w-[80vw] rounded-lg object-contain" />
  </div>
{/if}

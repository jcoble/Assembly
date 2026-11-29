<!--
  RunActionRow.svelte — one saved action in the Run panel's list.

  The row says what the action is called, the shortcut that starts it, where it
  stands right now, and the command it runs. Its run button is always on screen
  rather than hidden until hover: starting things is what this panel is for, and
  an action nobody can see how to start is an action nobody runs. The quieter
  controls — change it, open its page, forget it — are in the standard hover
  cluster, so the row reads the same as every other row in the app.
-->
<script lang="ts">
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import Pencil from '@lucide/svelte/icons/pencil';
  import Play from '@lucide/svelte/icons/play';
  import Square from '@lucide/svelte/icons/square';
  import Trash2 from '@lucide/svelte/icons/trash-2';

  import { Chip, type ChipTone } from '@/shared/ui/chip';
  import { HoverActionButton } from '@/shared/ui/hover-actions';
  import { IconButton } from '@/shared/ui/icon-button';
  import { ListRow } from '@/shared/ui/list-row';
  import type { ProjectActionRow } from '../model/projectActionDefinitions';

  interface Props {
    row: ProjectActionRow;
    /** A start or stop for this action is still in flight. */
    busy?: boolean;
    canStart?: boolean;
    onRun(): void;
    onStop(): void;
    onEdit(): void;
    onRemove(): void;
    onOpenPreview(): void;
  }
  let {
    row,
    busy = false,
    canStart = true,
    onRun,
    onStop,
    onEdit,
    onRemove,
    onOpenPreview
  }: Props = $props();

  const live = $derived(row.state === 'running' || row.state === 'starting');

  /** What each state means, said as a tone rather than a color. */
  const tone = $derived<ChipTone>(
    row.state === 'running'
      ? 'live'
      : row.state === 'starting'
        ? 'attention'
        : row.state === 'failed'
          ? 'bad'
          : 'neutral'
  );
</script>

<div class="flex min-w-0 items-center gap-1">
  <ListRow class="min-w-0 flex-1 overflow-hidden" actionsLabel={`Settings for ${row.definition.name}`}>
    <span class="flex min-w-0 flex-1 flex-col gap-0.5 py-0.5">
      <span class="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
        <span class="min-w-0 max-w-full truncate">{row.definition.name}</span>
        {#if row.definition.keybinding}
          <Chip class="max-w-full shrink font-mono">{row.definition.keybinding}</Chip>
        {/if}
        <Chip
          {tone}
          class="h-auto min-h-5 max-w-full shrink justify-start rounded-xl py-0.5 text-left leading-snug whitespace-normal break-words"
        >
          {row.statusLabel}
        </Chip>
      </span>
      <span class="min-w-0 truncate font-mono text-sm text-muted-foreground">
        {row.definition.script}
      </span>
    </span>

    {#snippet actions()}
      {#if row.definition.previewUrl}
        <HoverActionButton label="Open its page in the browser" tone="info" onclick={onOpenPreview}>
          <ExternalLink />
        </HoverActionButton>
      {/if}
      <HoverActionButton label={`Change ${row.definition.name}`} onclick={onEdit}>
        <Pencil />
      </HoverActionButton>
      <HoverActionButton label={`Forget ${row.definition.name}`} onclick={onRemove}>
        <Trash2 />
      </HoverActionButton>
    {/snippet}
  </ListRow>

  <div class="shrink-0">
    {#if live}
      <IconButton label={`Stop ${row.definition.name}`} disabled={busy} onclick={onStop}>
        <Square />
      </IconButton>
    {:else}
      <IconButton label={`Run ${row.definition.name}`} disabled={busy || !canStart} onclick={onRun}>
        <Play />
      </IconButton>
    {/if}
  </div>
</div>

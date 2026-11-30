<script lang="ts">
  /**
   * BrowserMiniComposer.svelte — the card that floats over the page being marked up.
   */
  import ArrowUp from '@lucide/svelte/icons/arrow-up';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import X from '@lucide/svelte/icons/x';

  import { Chip } from '@/shared/ui/chip';
  import { IconButton } from '@/shared/ui/icon-button';

  import {
    thumbnailCropStyle,
    type RenderedImageBox
  } from '../lib/annotationGeometry.ts';
  import {
    annotationCountLabel,
    annotationKind,
    type NumberedAnnotation
  } from '../lib/annotationList.ts';

  interface Props {
    description: string;
    annotations: readonly NumberedAnnotation[];
    inkCount?: number;
    backdrop: string | null;
    surface: { width: number; height: number };
    renderedBox?: RenderedImageBox;
    busy: boolean;
    disabled: boolean;
    listOpen: boolean;
    onDescriptionChange(value: string): void;
    onToggleList(): void;
    onRemove(id: string): void;
    onDiscard(): void;
    onSend(): void;
  }

  let {
    description,
    annotations,
    inkCount = 0,
    backdrop,
    surface,
    renderedBox,
    busy,
    disabled,
    listOpen,
    onDescriptionChange,
    onToggleList,
    onRemove,
    onDiscard,
    onSend
  }: Props = $props();

  const THUMB_WIDTH = 30;
  const THUMB_HEIGHT = 20;

  const marked = $derived(annotations.length > 0 || inkCount > 0);
  const canSend = $derived(!disabled && !busy && (description.trim().length > 0 || marked));
  const imageBox = $derived<RenderedImageBox>(
    renderedBox && renderedBox.width > 0 && renderedBox.height > 0
      ? renderedBox
      : { offsetX: 0, offsetY: 0, width: surface.width, height: surface.height }
  );

  function crop(item: NumberedAnnotation): string {
    const geom = thumbnailCropStyle(item.box, imageBox, {
      width: THUMB_WIDTH,
      height: THUMB_HEIGHT
    });
    return [
      `background-size:${geom.backgroundWidth}px ${geom.backgroundHeight}px`,
      `background-position:${geom.backgroundX}px ${geom.backgroundY}px`
    ].join(';');
  }

  function submit(event: SubmitEvent): void {
    event.preventDefault();
    if (canSend) onSend();
  }
</script>

<div class="composer" data-occludes-chat data-testid="browser-mini-composer">
  {#if listOpen && annotations.length > 0}
    <ul class="list" data-occludes-chat data-testid="browser-annotation-list">
      {#each annotations as item (item.id)}
        <li class="row">
          <span class="what">
            <span class="number">{item.number}</span>
            {#if backdrop}
              <span
                class="thumb"
                style={`background-image:url(${backdrop});${crop(item)}`}
                aria-hidden="true"
              ></span>
            {/if}
            <Chip tone="neutral">{annotationKind(item)}</Chip>
            <span class="spacer"></span>
            <IconButton
              label={`Remove annotation ${item.number}`}
              size="xs"
              variant="ghost"
              data-testid="browser-annotation-remove"
              onclick={() => onRemove(item.id)}
            >
              <X aria-hidden="true" />
            </IconButton>
          </span>
          <span class="said">{item.label || 'No note'}</span>
        </li>
      {/each}
    </ul>
  {/if}

  <form class="card" onsubmit={submit}>
    {#if marked}
      <div class="chip-row">
        <button
          type="button"
          class="count"
          aria-expanded={listOpen}
          data-testid="browser-annotation-count"
          onclick={onToggleList}
        >
          <MessageSquare aria-hidden="true" />
          {annotationCountLabel(annotations.length)}
        </button>
        <IconButton
          label="Discard these annotations"
          size="xs"
          variant="ghost"
          data-testid="browser-annotating-discard"
          onclick={onDiscard}
        >
          <X aria-hidden="true" />
        </IconButton>
      </div>
    {/if}

    <input
      class="say"
      aria-label="Describe the change"
      placeholder="Describe the change…"
      value={description}
      disabled={busy}
      data-testid="browser-mini-composer-input"
      oninput={(event) => onDescriptionChange(event.currentTarget.value)}
    />

    <div class="actions">
      <IconButton
        label={busy ? 'Sending' : 'Send to the session'}
        size="sm"
        variant="default"
        disabled={!canSend}
        data-testid="browser-annotation-send"
        onclick={() => onSend()}
      >
        <ArrowUp aria-hidden="true" />
      </IconButton>
    </div>
  </form>
</div>

<style>
  .composer {
    display: flex;
    width: min(720px, calc(100% - 32px));
    flex-direction: column;
    align-items: flex-start;
    gap: 8px;
  }

  .card {
    display: flex;
    width: 100%;
    flex-direction: column;
    gap: 10px;
    border: 1px solid var(--color-border);
    border-radius: 18px;
    background: var(--color-elevated);
    padding: 12px 14px;
    box-shadow: 0 16px 40px rgba(0, 0, 0, 0.38);
  }

  .list {
    display: flex;
    width: min(400px, 100%);
    max-height: 200px;
    flex-direction: column;
    overflow-y: auto;
    margin: 0;
    border: 1px solid var(--color-border);
    border-radius: 14px;
    background: var(--color-elevated);
    padding: 0;
    box-shadow: 0 16px 40px rgba(0, 0, 0, 0.38);
    list-style: none;
  }

  .row {
    display: flex;
    flex-direction: column;
    gap: 6px;
    border-bottom: 1px solid var(--color-border);
    padding: 10px 12px;
  }

  .row:last-child {
    border-bottom: 0;
  }

  .what {
    display: flex;
    min-width: 0;
    align-items: center;
    gap: 8px;
  }

  .spacer {
    flex: 1;
  }

  .thumb {
    display: block;
    height: 20px;
    width: 30px;
    flex: none;
    border: 1px solid var(--color-border);
    border-radius: 4px;
    background-color: var(--color-surface);
    background-repeat: no-repeat;
  }

  .number {
    display: inline-flex;
    height: 17px;
    min-width: 17px;
    flex: none;
    align-items: center;
    justify-content: center;
    border-radius: 999px;
    background: rgb(37, 99, 235);
    font-size: 12px;
    font-weight: 600;
    line-height: 1;
    color: rgb(255, 255, 255);
  }

  .said {
    overflow: hidden;
    font-size: 13px;
    color: var(--color-text);
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .chip-row {
    display: flex;
    align-items: center;
    gap: 2px;
    align-self: flex-start;
    border: 1px solid var(--color-border);
    border-radius: 999px;
    background: var(--color-surface);
    padding: 2px 4px 2px 2px;
  }

  .count {
    display: inline-flex;
    height: 22px;
    align-items: center;
    gap: 6px;
    border: 0;
    border-radius: 999px;
    background: transparent;
    padding: 0 6px;
    font-size: 12px;
    color: var(--color-text);
    cursor: pointer;
  }

  .count :global(svg) {
    height: 12px;
    width: 12px;
  }

  .say {
    width: 100%;
    min-width: 0;
    border: 0;
    background: transparent;
    padding: 2px 2px 8px;
    font-size: 14px;
    color: var(--color-text);
    outline: none;
  }

  .say::placeholder {
    color: var(--color-text-2);
  }

  .actions {
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 8px;
  }
</style>

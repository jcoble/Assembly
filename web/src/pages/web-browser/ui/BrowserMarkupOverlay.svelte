<script lang="ts">
  /**
   * BrowserMarkupOverlay.svelte — the annotation canvas, numbered badges, and
   * floating mini-composer layered over the browser page while marking up.
   */
  import type { AnnotationShape, PlacedAnnotationShape } from '../lib/annotationComposite.ts';
  import type { RenderedImageBox } from '../lib/annotationGeometry.ts';
  import type { NumberedAnnotation } from '../lib/annotationList.ts';
  import type { BrowserPanelTool, BrowserRect } from '../model/webBrowserTypes.ts';
  import AnnotationBadges from './AnnotationBadges.svelte';
  import AnnotationCanvas from './AnnotationCanvas.svelte';
  import BrowserMiniComposer from './BrowserMiniComposer.svelte';

  interface Props {
    tool: BrowserPanelTool;
    marks: readonly PlacedAnnotationShape[];
    annotations: readonly NumberedAnnotation[];
    inkCount: number;
    backdrop: string | null;
    highlight: BrowserRect | null;
    editingId: string | null;
    layerSize: { width: number; height: number };
    renderedBox?: RenderedImageBox;
    description: string;
    busy: boolean;
    listOpen: boolean;
    canSend: boolean;
    onAddShape(shape: AnnotationShape): void;
    onEraseShape(id: string): void;
    onHover(point: { x: number; y: number } | null): void;
    onPick(point: { x: number; y: number }): void;
    onResize(size: { width: number; height: number }): void;
    onLabel(id: string, label: string): void;
    onEdit(id: string): void;
    onDoneEditing(): void;
    onDescriptionChange(value: string): void;
    onToggleList(): void;
    onRemoveAnnotation(id: string): void;
    onDiscard(): void;
    onSend(): void;
  }

  let {
    tool,
    marks,
    annotations,
    inkCount,
    backdrop,
    highlight,
    editingId,
    layerSize,
    renderedBox,
    description,
    busy,
    listOpen,
    canSend,
    onAddShape,
    onEraseShape,
    onHover,
    onPick,
    onResize,
    onLabel,
    onEdit,
    onDoneEditing,
    onDescriptionChange,
    onToggleList,
    onRemoveAnnotation,
    onDiscard,
    onSend
  }: Props = $props();
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key !== 'Escape') return;
    if (editingId) {
      event.stopPropagation();
      onDoneEditing();
    } else if (listOpen) {
      event.stopPropagation();
      onToggleList();
    }
  }}
/>

<div class="markup-layer" data-occludes-chat data-testid="browser-markup-layer">
  <div class="still">
    <AnnotationCanvas
      {tool}
      shapes={marks}
      {backdrop}
      highlight={tool === 'element' ? highlight : null}
      onAdd={onAddShape}
      onErase={onEraseShape}
      {onHover}
      {onPick}
      {onResize}
    />
    <AnnotationBadges
      {annotations}
      {editingId}
      surface={layerSize}
      {onLabel}
      {onEdit}
      {onDoneEditing}
    />
    <div class="floating-composer">
      <BrowserMiniComposer
        {description}
        {annotations}
        {inkCount}
        {backdrop}
        surface={layerSize}
        {renderedBox}
        {busy}
        {listOpen}
        disabled={!canSend}
        {onDescriptionChange}
        {onToggleList}
        onRemove={onRemoveAnnotation}
        {onDiscard}
        {onSend}
      />
    </div>
  </div>
</div>

<style>
  .markup-layer {
    position: absolute;
    inset: 0;
    z-index: 4;
    display: grid;
    min-height: 0;
    overflow: hidden;
    background: var(--color-surface);
  }

  .still {
    position: relative;
    min-height: 0;
    height: 100%;
    width: 100%;
  }

  .floating-composer {
    position: absolute;
    right: 0;
    bottom: 16px;
    left: 0;
    display: flex;
    justify-content: center;
    pointer-events: none;
  }

  .floating-composer > :global(*) {
    pointer-events: auto;
  }
</style>

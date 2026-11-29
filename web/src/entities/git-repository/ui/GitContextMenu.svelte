<script lang="ts">
  import { onMount } from 'svelte';
  import {
    placeSourceControlContextMenu,
    type SourceControlContextMenuAction,
    type SourceControlContextMenuAnchor,
    type SourceControlContextMenuItem
  } from '../model/gitContextMenu';

  interface Props {
    anchor: SourceControlContextMenuAnchor;
    items: SourceControlContextMenuItem<SourceControlContextMenuAction, string>[];
    onSelect(action: SourceControlContextMenuAction): void;
    onClose(): void;
  }

  let { anchor, items, onSelect, onClose }: Props = $props();
  let menuElement = $state<HTMLDivElement | null>(null);
  let placement = $state({ left: 0, top: 0 });
  let measured = $state(false);

  function portalToBody(node: HTMLElement): { destroy(): void } {
    if (typeof document !== 'undefined') document.body.appendChild(node);
    return {
      destroy() {
        node.remove();
      }
    };
  }

  onMount(() => {
    const rect = menuElement?.getBoundingClientRect();
    if (rect) {
      placement = placeSourceControlContextMenu(anchor, {
        width: rect.width,
        height: rect.height
      });
      measured = true;
      menuElement?.focus();
    }
  });
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onClose();
    }
  }}
/>

<div use:portalToBody class="git-ctx-portal">
  <div
    class="dismiss-backdrop git-ctx-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      onClose();
    }}
    oncontextmenu={(event) => {
      event.preventDefault();
      onClose();
    }}
  ></div>

  <div
    bind:this={menuElement}
    data-testid="source-control-context-menu"
    data-occludes-chat
    class="source-control-context-menu"
    role="menu"
    tabindex="-1"
    aria-label="Source control actions"
    style={`left: ${placement.left}px; top: ${placement.top}px; visibility: ${measured ? 'visible' : 'hidden'}`}
    onclick={(event) => event.stopPropagation()}
    onkeydown={(event) => event.stopPropagation()}
    oncontextmenu={(event) => event.preventDefault()}
  >
    {#each items as item (item.id)}
      {#if item.id === 'copy-path' || item.id === 'copy-commit-path'}
        <div class="separator" role="separator"></div>
      {/if}
      <button
        type="button"
        role="menuitem"
        disabled={!item.enabled}
        onclick={() => item.enabled && onSelect(item.id)}
      >
        {item.label}
      </button>
    {/each}
  </div>
</div>

<style>
  .git-ctx-backdrop {
    z-index: 999;
  }

  .source-control-context-menu {
    position: fixed;
    z-index: 1000;
    min-width: 148px;
    overflow: hidden;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    padding: 4px;
    background: var(--menu-surface);
    color: var(--color-text);
    box-shadow: var(--shadow-md);
    outline: none;
  }

  button {
    display: flex;
    width: 100%;
    min-height: 26px;
    align-items: center;
    border: 0;
    border-radius: var(--radius-sm);
    padding: 4px 8px;
    background: transparent;
    color: inherit;
    font: inherit;
    font-size: 13px;
    text-align: left;
    cursor: pointer;
  }

  button:hover:not(:disabled),
  button:focus-visible:not(:disabled) {
    background: var(--color-elevated);
    outline: none;
  }

  button:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .separator {
    height: 1px;
    margin: 4px -4px;
    background: var(--color-border);
  }
</style>

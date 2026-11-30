<script lang="ts">
  /**
   * 1:1 right-click context menu for a session rail row (matching mac-command-bar's
   * SessionRowContextMenu look, full action roster, and Move-to-project submenu).
   * Renders a full-window `data-occludes-chat` backdrop so clicking anywhere outside
   * — including over native GPUIKit Chat — closes the menu immediately.
   */
  import { onMount } from 'svelte';
  import { projectDirectoryStore } from '@/entities/project';
  import { buildSessionRowMenuItems, type SessionRowMenuAction } from '../model/sessionRowMenu';
  import type { RailEntry } from '../model/sessionRailView';

  interface Props {
    entry: RailEntry;
    x: number;
    y: number;
    onAction: (entry: RailEntry, action: SessionRowMenuAction) => void;
    onMoveToProject: (entry: RailEntry, projectId: string) => Promise<void>;
    onClose: () => void;
  }

  let { entry, x, y, onAction, onMoveToProject, onClose }: Props = $props();

  let menuEl = $state<HTMLDivElement | null>(null);
  let left = $state(0);
  let top = $state(0);
  let choosingProject = $state(false);
  let moving = $state(false);

  const items = $derived(buildSessionRowMenuItems(entry));
  const targetMachine = $derived(entry.machine ?? 'local');
  const projects = $derived(
    projectDirectoryStore.list.filter((project) => (project.machine || 'local') === targetMachine)
  );

  onMount(() => {
    left = x;
    top = y;
    const rect = menuEl?.getBoundingClientRect();
    if (rect) {
      left = Math.max(8, Math.min(x, window.innerWidth - rect.width - 8));
      top = Math.max(8, Math.min(y, window.innerHeight - rect.height - 8));
    }
    menuEl?.focus();
  });

  async function handleMove(projectId: string): Promise<void> {
    moving = true;
    try {
      await onMoveToProject(entry, projectId);
      onClose();
    } finally {
      moving = false;
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onClose();
    }
  }}
/>

<div
  class="ctx-backdrop"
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
  bind:this={menuEl}
  class="ctx-menu"
  role="menu"
  tabindex="-1"
  data-occludes-chat
  style:left={`${left}px`}
  style:top={`${top}px`}
  style:max-height={`calc(100vh - ${top + 8}px)`}
  oncontextmenu={(event) => event.preventDefault()}
>
  {#if choosingProject}
    <button
      type="button"
      class="ctx-item"
      role="menuitem"
      disabled={moving}
      onclick={() => (choosingProject = false)}
    >
      ← Back
    </button>
    <span class="ctx-sep" role="separator"></span>
    {#if projects.length === 0}
      <div class="ctx-empty">No projects yet</div>
    {:else}
      {#each projects as project (project.id)}
        <button
          type="button"
          class="ctx-item"
          role="menuitem"
          disabled={moving}
          onclick={() => void handleMove(project.id)}
        >
          {project.title || project.id}
        </button>
      {/each}
    {/if}
  {:else}
    {#each items as item (item.id)}
      {#if item.startsGroup}
        <span class="ctx-sep" role="separator"></span>
      {/if}
      <button
        type="button"
        class="ctx-item"
        class:destructive={item.destructive}
        role="menuitem"
        disabled={!item.enabled}
        title={item.enabled ? (item.hint ?? item.label) : (item.disabledReason ?? item.label)}
        onclick={() => {
          if (!item.enabled) return;
          if (item.id === 'move-to-project') {
            choosingProject = true;
            void projectDirectoryStore.reload();
            return;
          }
          onAction(entry, item.id);
          onClose();
        }}
      >
        {item.label}
      </button>
    {/each}
  {/if}
</div>

<style>
  .ctx-backdrop {
    position: fixed;
    inset: 0;
    z-index: 999;
    background: transparent;
  }

  .ctx-menu {
    position: fixed;
    z-index: 1000;
    display: flex;
    flex-direction: column;
    overflow-y: auto;
    width: 224px;
    box-sizing: border-box;
    padding: 4px;
    border: 1px solid rgba(255, 255, 255, 0.08);
    border-radius: 6px;
    background: var(--menu-surface);
    box-shadow:
      0 16px 24px rgba(0, 0, 0, 0.36),
      0 6px 8px rgba(0, 0, 0, 0.22);
    outline: none;
  }

  .ctx-item {
    width: 100%;
    min-height: 32px;
    padding: 4px 12px;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 13px;
    font-weight: 400;
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .ctx-item:hover:not(:disabled),
  .ctx-item:focus-visible:not(:disabled) {
    background: color-mix(in srgb, var(--color-text) 10%, transparent);
    outline: none;
  }

  .ctx-item:disabled {
    color: var(--color-disabled-text);
    cursor: not-allowed;
  }

  .ctx-item.destructive {
    color: var(--color-bad);
  }

  .ctx-sep {
    display: block;
    height: 1px;
    margin: 4px;
    background: var(--color-border);
    flex-shrink: 0;
  }

  .ctx-empty {
    padding: 6px 12px;
    font-size: 12px;
    color: var(--color-text-3);
  }
</style>

<script lang="ts">
  /**
   * FilesContextMenu.svelte — `[data-occludes-chat]` context menu rendered on top of `#native-files-slot`
   * at the exact cursor position emitted by native GPUIKit `HybridFilesPane`.
   */

  export interface NativeFilesContextMenuRequest {
    x: number;
    y: number;
    path: string;
    isDirectory: boolean;
    readOnly: boolean;
    hasClipboard: boolean;
    isLocal: boolean;
    includeExcluded: boolean;
  }

  interface MenuItem {
    id: string;
    label: string;
    disabled?: boolean;
    danger?: boolean;
    separatorBefore?: boolean;
  }

  interface Props {
    menu: NativeFilesContextMenuRequest;
    onSelect: (actionId: string, menu: NativeFilesContextMenuRequest) => void;
    onClose: () => void;
  }

  let { menu, onSelect, onClose }: Props = $props();

  const isMac =
    typeof navigator !== 'undefined' && /mac|iphone|ipad/i.test(navigator.platform || navigator.userAgent);

  const items = $derived.by((): MenuItem[] => {
    const out: MenuItem[] = [];
    const hasPath = menu.path.length > 0;

    if (menu.isDirectory || !hasPath) {
      out.push(
        { id: 'newFile', label: 'New File', disabled: menu.readOnly },
        { id: 'newFolder', label: 'New Folder', disabled: menu.readOnly },
        { id: 'paste', label: 'Paste', disabled: menu.readOnly || !menu.hasClipboard }
      );
    }

    if (hasPath && !menu.isDirectory) {
      out.push(
        { id: 'openTimeline', label: 'Open Timeline' },
        { id: 'gitFileHistory', label: 'Git: View File History' }
      );
    }

    if (hasPath) {
      out.push(
        { id: 'cut', label: 'Cut', disabled: menu.readOnly, separatorBefore: out.length > 0 },
        { id: 'copy', label: 'Copy' },
        { id: 'copyPath', label: 'Copy Path' },
        { id: 'copyRelativePath', label: 'Copy Relative Path' },
        { id: 'rename', label: 'Rename', disabled: menu.readOnly, separatorBefore: true },
        { id: 'delete', label: 'Delete', disabled: menu.readOnly, danger: true }
      );
      if (menu.isLocal) {
        out.push({
          id: 'reveal',
          label: isMac ? 'Reveal in Finder' : 'Reveal in File Manager',
          separatorBefore: true
        });
      }
    }

    out.push(
      { id: 'refresh', label: 'Refresh', separatorBefore: out.length > 0 },
      {
        id: 'toggleExcluded',
        label: menu.includeExcluded ? 'Hide Excluded Files' : 'Show Excluded Files'
      }
    );
    return out;
  });

  const position = $derived.by(() => {
    const menuWidth = 210;
    const separatorCount = items.filter((item) => item.separatorBefore).length;
    const menuHeight = items.length * 30 + separatorCount * 10 + 16;
    const vw = typeof window !== 'undefined' ? window.innerWidth : 1280;
    const vh = typeof window !== 'undefined' ? window.innerHeight : 800;
    const left = Math.max(8, Math.min(menu.x, vw - menuWidth - 8));
    const top = Math.max(8, Math.min(menu.y, vh - menuHeight - 16));
    return { left, top };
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

<div
  class="menu-backdrop"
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
  class="files-context-menu glass-popover"
  role="menu"
  data-occludes-chat
  style:left={`${position.left}px`}
  style:top={`${position.top}px`}
>
  {#each items as item (item.id)}
    {#if item.separatorBefore}
      <div class="menu-sep" role="separator"></div>
    {/if}
    <button
      type="button"
      class="menu-row"
      class:danger={item.danger}
      disabled={item.disabled}
      role="menuitem"
      onclick={() => {
        const snapshot = menu;
        onSelect(item.id, snapshot);
        onClose();
      }}
    >
      {item.label}
    </button>
  {/each}
</div>

<style>
  .menu-backdrop {
    position: fixed;
    inset: 0;
    z-index: 290;
    background: transparent;
  }

  .files-context-menu {
    position: fixed;
    z-index: 291;
    min-width: 196px;
    max-width: 240px;
    padding: 5px;
    border-radius: var(--radius-md);
    border: 1px solid var(--color-border);
    background: var(--menu-surface);
    box-shadow: var(--shadow-lg);
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .menu-sep {
    height: 1px;
    margin: 4px 6px;
    background: var(--color-border);
  }

  .menu-row {
    width: 100%;
    padding: 6px 10px;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font-size: 12.5px;
    line-height: 1.25;
    text-align: left;
    cursor: pointer;
  }

  .menu-row:hover:not(:disabled) {
    background: var(--color-selected);
  }

  .menu-row:disabled {
    color: var(--color-disabled-text);
    cursor: not-allowed;
  }

  .menu-row.danger:not(:disabled) {
    color: var(--color-bad);
  }
</style>

<script lang="ts">
  /**
   * FileExplorerPage.svelte — lean SvelteKit hybrid host for the native GPUIKit `HybridFilesPane`.
   *
   * Mounts the transparent `#native-files-slot` cutout registered with `NativeChatSlotBridge`, syncs the
   * unified workspace target (`Explicit Override > Agent CWD Follow FolderView > Session Checkout`)
   * and refresh revisions to GPUI, renders `[data-occludes-chat]` context menus and confirmation
   * dialogs above the live GPUI tree, and keeps the optional collapsible `FileHistoryPane` footer.
   */
  import { onDestroy, untrack } from 'svelte';

  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import {
    describeOtherProjectReadOnlyReason,
    findSessionWorkingInFolder
  } from '@/features/other-project-picker';
  import {
    getNativeChatSlotBridge,
    hasNativeHostIpc,
    refreshNativeFiles,
    sendNativeFilesCommand,
    setNativeFilesTarget,
    subscribeHybridHostEvents
  } from '@/shared/native-host';
  import {
    folderViewId,
    workbenchNavigationStore,
    workbenchSignalsStore,
    workbenchTargetKey,
    type WorkbenchTarget
  } from '@/shared/routing';

  import FileHistoryPane from './FileHistoryPane.svelte';
  import FilesConfirmDialog, {
    type FilesConfirmDialogRequest
  } from './FilesConfirmDialog.svelte';
  import FilesContextMenu, {
    type NativeFilesContextMenuRequest
  } from './FilesContextMenu.svelte';

  interface Props {
    visible?: boolean;
    isPathDirty?: (path?: string | null, target?: WorkbenchTarget | null) => boolean;
  }

  let { visible = true, isPathDirty }: Props = $props();

  const nativeBridge = getNativeChatSlotBridge();
  const nativeHost = hasNativeHostIpc();

  let slotEl = $state<HTMLDivElement | null>(null);
  let contextMenu = $state<NativeFilesContextMenuRequest | null>(null);
  let confirmDialog = $state<FilesConfirmDialogRequest | null>(null);
  let selectedPath = $state<string | null>(null);
  let selectedIsDirectory = $state(false);
  let resolvedCheckoutRoot = $state<string | null>(null);
  let fileHistoryOpen = $state(false);
  let lastTargetPayload = '';
  let lastSignalRevision = untrack(() => workbenchSignalsStore.fileTreeRevision);
  let lastBaseTargetKey = '';

  // Unified priority target (`Explicit Override > Agent CWD Follow FolderView > Session Checkout`).
  // Kept free of `resolvedCheckoutRoot` so owner resolution never bounces GPUI's `FilesTarget::identity_changed`.
  const nativeTarget = $derived(sessionInspectedTargetStore.target);

  // Target used by SvelteKit features (`FileHistoryPane`, `gitFileHistory`, `isPathDirty`, `onOpenFile`),
  // enriching mirrored remote sessions with the `checkoutRoot` resolved locally by GPUI via `files/owner`.
  const effectiveTarget = $derived.by((): WorkbenchTarget | null => {
    if (
      nativeTarget?.kind === 'session' &&
      !nativeTarget.checkoutRoot &&
      resolvedCheckoutRoot
    ) {
      return { ...nativeTarget, checkoutRoot: resolvedCheckoutRoot };
    }
    return nativeTarget;
  });

  const workingInFolder = $derived(
    nativeTarget?.kind === 'folder-view'
      ? findSessionWorkingInFolder(
          nativeTarget.machine,
          nativeTarget.folder,
          sessionDirectoryStore.list,
          sessionSelectionStore.selectedId
        )
      : null
  );

  const readOnlyReason = $derived(describeOtherProjectReadOnlyReason(workingInFolder));

  const activeEditorPath = $derived.by(() => {
    const tab = workbenchNavigationStore.activeSecondaryTab;
    return tab?.kind === 'code-editor' && tab.payload?.path ? tab.payload.path : null;
  });

  const historyRelativePath = $derived(
    selectedPath && !selectedIsDirectory ? selectedPath : (activeEditorPath ?? '')
  );
  const historyFileName = $derived(
    historyRelativePath ? historyRelativePath.split('/').pop() || historyRelativePath : ''
  );

  $effect(() => {
    const key = nativeTarget ? workbenchTargetKey(nativeTarget) : '';
    if (key === lastBaseTargetKey) return;
    lastBaseTargetKey = key;
    contextMenu = null;
    confirmDialog = null;
    selectedPath = null;
    selectedIsDirectory = false;
    resolvedCheckoutRoot = null;
  });

  // Sync target BEFORE registering `#native-files-slot` so returning to Files after switching sessions
  // never emits `Slot { files_hole }` ahead of `SetFilesTarget` (eliminating a 1-frame stale-session flash).
  $effect(() => {
    if (!nativeHost) return;
    const target = nativeTarget;
    const ro = readOnlyReason;
    const payload = target
      ? target.kind === 'session'
        ? {
            sessionId: target.sessionId,
            machine: target.machine,
            checkoutRoot: target.checkoutRoot,
            folderViewId: null,
            readOnlyReason: ro
          }
        : {
            sessionId: null,
            machine: target.machine,
            checkoutRoot: target.folder,
            folderViewId: folderViewId(target.projectId, target.folder),
            readOnlyReason: ro
          }
      : {
          sessionId: null,
          machine: null,
          checkoutRoot: null,
          folderViewId: null,
          readOnlyReason: null
        };
    const serialized = JSON.stringify(payload);
    if (serialized === lastTargetPayload) return;
    lastTargetPayload = serialized;
    setNativeFilesTarget(payload);
  });

  $effect(() => {
    if (nativeHost && visible && slotEl) {
      nativeBridge?.setFilesSlotElement(slotEl);
    } else {
      nativeBridge?.setFilesSlotElement(null);
    }
  });

  $effect(() => {
    const rev = workbenchSignalsStore.fileTreeRevision;
    if (!nativeHost || !visible || rev === lastSignalRevision) return;
    lastSignalRevision = rev;
    refreshNativeFiles();
  });

  $effect(() => {
    if (!visible) {
      contextMenu = null;
      confirmDialog = null;
    }
  });

  $effect(() => {
    if (!nativeHost) return;
    return subscribeHybridHostEvents((event) => {
      if (event.type === 'filesContextMenu') {
        if (!visible) return;
        contextMenu = {
          x: event.x,
          y: event.y,
          path: event.path,
          isDirectory: event.isDirectory,
          readOnly: event.readOnly,
          hasClipboard: event.hasClipboard,
          isLocal: event.isLocal,
          includeExcluded: event.includeExcluded
        };
      } else if (event.type === 'filesSelectedPath') {
        selectedPath = event.path;
        selectedIsDirectory = event.isDirectory;
        if (event.checkoutRoot) {
          resolvedCheckoutRoot = event.checkoutRoot;
        }
      }
    });
  });

  function handleMenuAction(actionId: string, active: NativeFilesContextMenuRequest): void {
    contextMenu = null;
    const { path, isDirectory } = active;
    if (actionId === 'openTimeline' && path && !isDirectory) {
      selectedPath = path;
      selectedIsDirectory = false;
      fileHistoryOpen = true;
      return;
    }
    if (actionId === 'gitFileHistory' && path && !isDirectory && effectiveTarget) {
      const name = path.split('/').pop() || path;
      workbenchNavigationStore.openSecondaryTab('git-history', `${name} history`, {
        target: effectiveTarget,
        path
      });
      return;
    }
    if (actionId === 'delete' && path) {
      confirmDialog = {
        kind: 'delete',
        path,
        isDirectory,
        dirty: !isDirectory && Boolean(isPathDirty?.(path, effectiveTarget))
      };
      return;
    }
    if (actionId === 'rename' && path && !isDirectory && isPathDirty?.(path, effectiveTarget)) {
      confirmDialog = {
        kind: 'rename-dirty',
        path,
        isDirectory: false,
        dirty: true
      };
      return;
    }
    sendNativeFilesCommand(actionId, path);
  }

  function confirmModalAction(): void {
    const pending = confirmDialog;
    confirmDialog = null;
    if (!pending) return;
    if (pending.kind === 'delete') {
      sendNativeFilesCommand('delete', pending.path);
    } else {
      sendNativeFilesCommand('rename', pending.path);
    }
  }

  onDestroy(() => {
    nativeBridge?.setFilesSlotElement(null);
  });
</script>

<div class="files-host" data-testid="files-panel">
  {#if nativeHost}
    <div id="native-files-slot" class="native-files-slot" bind:this={slotEl}></div>

    {#if effectiveTarget}
      <div class="history-footer">
        <FileHistoryPane
          {visible}
          target={effectiveTarget}
          relativePath={historyRelativePath}
          fileName={historyFileName}
          bind:open={fileHistoryOpen}
          onOpenFile={() =>
            effectiveTarget &&
            historyRelativePath &&
            workbenchNavigationStore.openFile({ target: effectiveTarget, path: historyRelativePath })}
          onOpenLarge={() =>
            effectiveTarget &&
            historyRelativePath &&
            workbenchNavigationStore.openSecondaryTab(
              'git-history',
              `${historyFileName} history`,
              { target: effectiveTarget, path: historyRelativePath }
            )}
        />
      </div>
    {/if}

    {#if contextMenu}
      <FilesContextMenu
        menu={contextMenu}
        onSelect={handleMenuAction}
        onClose={() => (contextMenu = null)}
      />
    {/if}

    {#if confirmDialog}
      <FilesConfirmDialog
        dialog={confirmDialog}
        onConfirm={confirmModalAction}
        onCancel={() => (confirmDialog = null)}
      />
    {/if}
  {:else}
    <div class="standalone-empty">
      Files view renders natively inside the Assembly desktop window.
    </div>
  {/if}
</div>

<style>
  .files-host {
    display: flex;
    flex-direction: column;
    width: 100%;
    height: 100%;
    min-height: 0;
    background: transparent;
  }

  .native-files-slot {
    flex: 1;
    min-height: 0;
    width: 100%;
    background: transparent;
    pointer-events: none;
  }

  .history-footer {
    flex-shrink: 0;
    background: var(--color-surface);
  }

  .standalone-empty {
    padding: 16px 12px;
    color: var(--color-text-3);
    font-size: 12.5px;
    line-height: 1.45;
  }
</style>

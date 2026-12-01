<script lang="ts">
  /**
   * FileExplorerPage.svelte — lean SvelteKit hybrid host for the native GPUIKit `HybridFilesPane`.
   *
   * Mounts the transparent `#native-files-slot` cutout registered with `NativeChatSlotBridge`, syncs the active
   * session or folder-view target and refresh revisions to GPUI, renders `[data-occludes-chat]` context menus and
   * confirmation dialogs above the live GPUI tree, and keeps the optional collapsible `FileHistoryPane` footer.
   */
  import Folder from '@lucide/svelte/icons/folder';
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
  import { createAbortScope } from '@/shared/lib';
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
  import { Button } from '@/shared/ui/button';
  import * as Select from '@/shared/ui/select';

  import {
    applySessionCheckoutFromFiles,
    fetchExplorerCheckouts,
    type ExplorerCheckoutOption
  } from '../api/fileExplorerSocket';
  import FileHistoryPane from './FileHistoryPane.svelte';
  import FilesContextMenu, {
    type NativeFilesContextMenuRequest
  } from './FilesContextMenu.svelte';

  interface Props {
    visible?: boolean;
    isPathDirty?: (path?: string | null, target?: WorkbenchTarget | null) => boolean;
  }

  let { visible = true, isPathDirty }: Props = $props();

  const READ_ONLY_CHECKOUT_MSG =
    'This worktree is open for reading only — switch back to the session folder to change it.';

  const nativeBridge = getNativeChatSlotBridge();
  const nativeHost = hasNativeHostIpc();
  const checkoutScope = createAbortScope();

  let slotEl = $state<HTMLDivElement | null>(null);
  let inspectedCheckout = $state('');
  let checkouts = $state<ExplorerCheckoutOption[]>([]);
  let scopePickerOpen = $state(false);
  let checkoutBusy = $state(false);
  let checkoutError = $state<string | null>(null);
  let contextMenu = $state<NativeFilesContextMenuRequest | null>(null);
  let confirmDialog = $state<{
    kind: 'delete' | 'rename-dirty';
    path: string;
    isDirectory: boolean;
    dirty: boolean;
  } | null>(null);
  let selectedPath = $state<string | null>(null);
  let selectedIsDirectory = $state(false);
  let fileHistoryOpen = $state(false);
  let lastTargetPayload = '';
  let lastSignalRevision = untrack(() => workbenchSignalsStore.fileTreeRevision);
  let lastBaseTargetKey = '';

  function normalizePath(path: string): string {
    return path.replace(/\/+$/, '') || (path.startsWith('/') ? '/' : '');
  }

  function folderLabel(path: string): string {
    const clean = normalizePath(path);
    const parts = clean.split('/').filter(Boolean);
    return parts.at(-1) || clean || 'Session folder';
  }

  const baseTarget = $derived(sessionInspectedTargetStore.target);
  const viewing = $derived(sessionInspectedTargetStore.folderOverride !== null);
  const baseRoot = $derived(
    baseTarget
      ? (baseTarget.kind === 'session' ? (baseTarget.checkoutRoot ?? '') : baseTarget.folder).trim()
      : ''
  );

  const effectiveTarget = $derived.by((): WorkbenchTarget | null => {
    if (!baseTarget) return null;
    if (
      inspectedCheckout &&
      normalizePath(inspectedCheckout) !== normalizePath(baseRoot) &&
      baseTarget.projectId
    ) {
      return {
        kind: 'folder-view',
        machine: baseTarget.machine,
        projectId: baseTarget.projectId,
        folder: inspectedCheckout
      };
    }
    return baseTarget;
  });

  const workingInFolder = $derived(
    sessionInspectedTargetStore.folderOverride
      ? findSessionWorkingInFolder(
          sessionInspectedTargetStore.folderOverride.machine,
          sessionInspectedTargetStore.folderOverride.folder,
          sessionDirectoryStore.list,
          sessionSelectionStore.selectedId
        )
      : null
  );

  const inspectingOtherWorktree = $derived(
    Boolean(inspectedCheckout) && normalizePath(inspectedCheckout) !== normalizePath(baseRoot)
  );

  const readOnlyReason = $derived(
    describeOtherProjectReadOnlyReason(workingInFolder) ||
      (inspectingOtherWorktree ? READ_ONLY_CHECKOUT_MSG : null)
  );

  const scopeOptions = $derived.by(() => {
    if (viewing || !baseRoot || checkouts.length <= 1) return [];
    const normBase = normalizePath(baseRoot);
    return [
      { path: normBase, label: `${folderLabel(baseRoot)} (session)` },
      ...checkouts
        .filter((item) => normalizePath(item.path) !== normBase)
        .map((item) => ({
          path: normalizePath(item.path),
          label: item.branch.trim()
            ? `${folderLabel(item.path)} — ${item.branch.trim()}`
            : folderLabel(item.path)
        }))
    ];
  });

  const activeScopeValue = $derived(normalizePath(inspectedCheckout || baseRoot));
  const activeScopeLabel = $derived.by(() => {
    const found = scopeOptions.find((opt) => opt.path === activeScopeValue);
    return found ? found.label : folderLabel(activeScopeValue);
  });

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
    const key = baseTarget ? workbenchTargetKey(baseTarget) : '';
    if (key === lastBaseTargetKey) return;
    lastBaseTargetKey = key;
    inspectedCheckout = '';
    checkoutError = null;
    contextMenu = null;
    confirmDialog = null;
    selectedPath = null;
    selectedIsDirectory = false;
  });

  // Sync target BEFORE registering `#native-files-slot` so returning to Files after switching sessions
  // never emits `Slot { files_hole }` ahead of `SetFilesTarget` (eliminating a 1-frame stale-session flash).
  $effect(() => {
    if (!nativeHost) return;
    const target = effectiveTarget;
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
    const activeBase = baseTarget;
    const isVisible = visible;
    const isViewing = viewing;
    return untrack(() => {
      const signal = checkoutScope.next();
      if (!nativeHost || !isVisible || !activeBase || isViewing) {
        checkouts = [];
        return;
      }
      void loadCheckouts(activeBase, signal);
    });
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
      }
    });
  });

  async function loadCheckouts(target: WorkbenchTarget, signal: AbortSignal): Promise<void> {
    const list = await fetchExplorerCheckouts(target, signal);
    if (signal.aborted) return;
    const seen = new Map<string, ExplorerCheckoutOption>();
    for (const item of list) {
      const key = normalizePath(item.path);
      if (key) seen.set(key, item);
    }
    checkouts = [...seen.values()];
  }

  async function handleUseSessionCheckout(): Promise<void> {
    if (!inspectingOtherWorktree || checkoutBusy || !inspectedCheckout) return;
    checkoutBusy = true;
    checkoutError = null;
    try {
      await applySessionCheckoutFromFiles(inspectedCheckout);
    } catch (error) {
      checkoutError = error instanceof Error ? error.message : String(error);
    } finally {
      checkoutBusy = false;
    }
  }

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
    checkoutScope.dispose();
    nativeBridge?.setFilesSlotElement(null);
  });
</script>

<div class="files-host" data-testid="files-panel">
  {#if nativeHost}
    {#if scopeOptions.length > 0}
      {#if scopePickerOpen}
        <div
          class="scope-backdrop"
          data-occludes-chat
          aria-hidden="true"
          onpointerdown={(event) => {
            event.stopPropagation();
            scopePickerOpen = false;
          }}
        ></div>
      {/if}
      <div class="checkout-bar">
        <Select.Root
          type="single"
          bind:open={scopePickerOpen}
          value={activeScopeValue}
          onValueChange={(value) => {
            scopePickerOpen = false;
            const chosen = normalizePath(value);
            inspectedCheckout = !chosen || chosen === normalizePath(baseRoot) ? '' : chosen;
          }}
        >
          <Select.Trigger
            size="sm"
            class="min-w-0 max-w-full flex-1 border-transparent bg-secondary pr-2 pl-2.5 text-[12.5px] data-[size=sm]:h-7 data-[size=sm]:rounded-full"
            aria-label="Checkout folder"
          >
            <Folder class="size-[13px] shrink-0 text-muted-foreground" aria-hidden="true" />
            <span class="min-w-0 truncate">{activeScopeLabel}</span>
          </Select.Trigger>
          <Select.Content class="min-w-[220px] z-[261] animate-none!" data-occludes-chat>
            {#each scopeOptions as option (option.path)}
              <Select.Item value={option.path} label={option.label} />
            {/each}
          </Select.Content>
        </Select.Root>

        {#if inspectingOtherWorktree}
          <Button
            size="sm"
            variant="outline"
            class="h-7 shrink-0 rounded-full px-2.5 text-[12px]"
            disabled={checkoutBusy}
            onclick={() => void handleUseSessionCheckout()}
          >
            {checkoutBusy ? 'Changing…' : 'Use as session folder'}
          </Button>
        {/if}
      </div>
      {#if checkoutError}
        <p class="checkout-error">{checkoutError}</p>
      {/if}
    {/if}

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
      <div
        class="modal-scrim"
        role="presentation"
        data-occludes-chat
        onpointerdown={(event) => {
          if (event.target === event.currentTarget) confirmDialog = null;
        }}
      >
        <div class="modal-card" role="dialog" aria-modal="true" data-occludes-chat>
          <h3>{confirmDialog.kind === 'delete' ? 'Move to Trash?' : 'Unsaved editor changes'}</h3>
          <p class="modal-path">{confirmDialog.path}</p>
          {#if confirmDialog.dirty}
            <p class="modal-warning">
              This file has unsaved changes in an open editor tab. Save or discard them first to avoid losing edits.
            </p>
          {/if}
          <div class="modal-actions">
            <Button size="sm" variant="ghost" onclick={() => (confirmDialog = null)}>Cancel</Button>
            <Button
              size="sm"
              variant={confirmDialog.kind === 'delete' ? 'destructive' : 'default'}
              onclick={confirmModalAction}
            >
              {confirmDialog.kind === 'delete' ? 'Move to Trash' : 'Rename anyway'}
            </Button>
          </div>
        </div>
      </div>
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

  .checkout-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    background: var(--color-surface);
    border-bottom: 1px solid var(--color-border);
    flex-shrink: 0;
  }

  .checkout-error {
    margin: 0;
    padding: 4px 10px;
    background: var(--color-surface);
    color: var(--color-bad);
    font-size: 12px;
    border-bottom: 1px solid var(--color-border);
  }

  .scope-backdrop {
    position: fixed;
    inset: 0;
    z-index: 260;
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

  .modal-scrim {
    position: fixed;
    inset: 0;
    z-index: 310;
    background: var(--color-scrim);
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
  }

  .modal-card {
    width: min(360px, 100%);
    padding: 16px;
    border-radius: var(--radius-md);
    border: 1px solid var(--color-border);
    background: var(--menu-surface);
    box-shadow: var(--shadow-lg);
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .modal-card h3 {
    margin: 0;
    font-size: 14px;
    font-weight: 600;
    color: var(--color-text);
  }

  .modal-path {
    margin: 0;
    font-family: var(--font-mono);
    font-size: 12px;
    color: var(--color-text-2);
    word-break: break-all;
  }

  .modal-warning {
    margin: 0;
    font-size: 12px;
    line-height: 1.4;
    color: var(--color-attention);
  }

  .modal-actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 4px;
  }
</style>

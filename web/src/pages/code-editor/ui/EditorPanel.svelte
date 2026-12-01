<script lang="ts">
  /**
   * Code Editor panel: single CodeMirror 6 view, Markdown & HTML Preview, conflict banner,
   * outside-project read-only banner, status bar, and unsaved-changes confirmation dialog.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/EditorPanel.svelte`,
   * backed by live `.NET` chunked `/socket/bulk` file IO (`codeEditorSessionOps.ts`).
   */
  import { onMount, untrack } from 'svelte';

  import { appSettingsStore } from '@/shared/config';
  import { parseRemoteWorkspacePath } from '@/shared/lib';
  import { workbenchNavigationStore, workbenchTargetKey, type WorkbenchTarget } from '@/shared/routing';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import type { StoredEditorViewState } from '../lib/codeMirrorLifecycle';
  import { clearLanguageIntelligenceBar, publishLanguageIntelligenceBar } from '../model/codeEditorLanguageIntelligenceBar.svelte';
  import { createLanguageServerGate, readLanguageServerState, statusMessageIsAboutThisFile } from '../model/codeEditorLanguageServerStatus';
  import { isHtmlFile, isMarkdownFile, markdownPreviewDefault, rasterImageMimeType, type MarkdownView } from '../model/codeEditorMarkdownPreview';
  import { onOpenFile, type OpenFileRequest } from '../model/codeEditorOpenFileBus';
  import {
    applyEditorWorkspaceEdits, describeLanguageIntelligenceTitle, languageServerEnabledForLanguage,
    lookupEditorCodeActions, previewOrPlaceholderForFile, recordForEditorPath, saveAllDirtyEditorFiles
  } from '../model/codeEditorPanelStatus';
  import { createEditorSessionIo, type EditorImagePreview } from '../model/codeEditorSessionOps';
  import { codeEditorSourceIntelligence } from '../model/codeEditorSourceIntelligence';
  import {
    activateCodeEditor, activeCodeEditorFile, clearCodeEditorCloseTabRequest,
    clearPendingCodeEditorOperations, codeEditorFileFor, codeEditorState, disposeCodeEditorTab,
    openCodeEditorFile, registerCodeEditorDisposeHook, resetCodeEditorState, revealCodeEditorLine,
    setCodeEditorFileDraft, setCodeEditorFilePreview, setCodeEditorSymbols, unlockCodeEditorFile,
    type OpenEditorFile
  } from '../model/codeEditorStore.svelte';
  import { editorFileKey, needsRead } from '../model/codeEditorStoreOps';
  import type { SourceDiagnostic, SourceSymbol } from '../model/codeEditorTypes';
  import type CodeMirrorSourceEditor from './CodeMirrorSourceEditor.svelte';
  import EditorBreadcrumbBar from './EditorBreadcrumbBar.svelte';
  import EditorCanvasBanners from './EditorCanvasBanners.svelte';
  import EditorStatusFooter from './EditorStatusFooter.svelte';
  import EditorUnsavedDialog from './EditorUnsavedDialog.svelte';
  import type SourceMarkdownPreview from './SourceMarkdownPreview.svelte';

  interface Props {
    target?: WorkbenchTarget | null; sessionRoot?: string; showing?: boolean; rootAvailable?: boolean;
    onCloseTab?: (tabId: string) => void; onCloseAllEditorTabs?: () => void;
  }
  let { target = null, sessionRoot = '', showing = true, rootAvailable = true, onCloseTab, onCloseAllEditorTabs }: Props = $props();

  const languageServerGate = createLanguageServerGate();
  const NO_DIAGNOSTICS: SourceDiagnostic[] = [];

  let CodeEditor = $state<typeof CodeMirrorSourceEditor | null>(null);
  let MarkdownPreview = $state<typeof SourceMarkdownPreview | null>(null);
  let codeEditor = $state<{
    captureViewStates(paths: readonly string[]): Record<string, StoredEditorViewState>;
    disposeTabModel(path: string): boolean;
    disposeAllTabModels(): void;
    refreshReferenceCounts(): void;
    releaseSessionResources(): void;
  } | null>(null);

  let editorLoadError = $state<string | null>(null);
  let loadingEditorComponent = false;
  let destroyed = false;

  type CloseRequest = { kind: 'file'; fileKey: string; tabId?: string | null } | { kind: 'all' };
  let closeRequest = $state<CloseRequest | null>(null);
  let closeDialogOpen = $state(false);
  let closeActionBusy = $state(false);

  let markdownViewByKey = $state<Record<string, MarkdownView>>({});
  const markdownScrollByKey = new Map<string, number>();
  let imagePreviewsByKey = $state<Record<string, EditorImagePreview>>({});
  let binaryImageNote = $state<string | null>(null);
  let diagnosticsByKey = $state<Record<string, SourceDiagnostic[]>>({});
  let languageServerStatus = $state<unknown>(null);
  let restoredViewStates = $state<Record<string, StoredEditorViewState>>({});
  let lastHandledCloseSeq = 0;

  function setImagePreview(fileKey: string, next: EditorImagePreview | null): void {
    const prev = imagePreviewsByKey[fileKey];
    if (prev && prev.url !== next?.url) URL.revokeObjectURL(prev.url);
    if (next) imagePreviewsByKey = { ...imagePreviewsByKey, [fileKey]: next };
    else if (prev) { const { [fileKey]: _removed, ...rest } = imagePreviewsByKey; imagePreviewsByKey = rest; }
  }
  function releaseImagePreview(fileKey: string | null = null): void {
    if (fileKey) { setImagePreview(fileKey, null); return; }
    for (const item of Object.values(imagePreviewsByKey)) URL.revokeObjectURL(item.url);
    imagePreviewsByKey = {};
  }
  function targetCheckoutRoot(value: WorkbenchTarget | null | undefined): string {
    return !value ? '' : value.kind === 'folder-view' ? value.folder : (value.checkoutRoot ?? '');
  }

  const activeFile = $derived(activeCodeEditorFile());
  const activeTarget = $derived(activeFile?.target ?? target ?? null);
  const activeProjectRoot = $derived(
    targetCheckoutRoot(activeTarget) || codeEditorState.projectRoot || sessionRoot
  );
  const activeImageMimeType = $derived(rasterImageMimeType(activeFile?.fileName));
  const activeImagePreview = $derived(activeFile ? (imagePreviewsByKey[activeFile.key] ?? null) : null);
  const activeFileReadOnly = $derived(Boolean(activeFile?.readOnlyReason));
  const activeFileIsMarkdown = $derived(isMarkdownFile(activeFile?.fileName));
  const activeFileIsHtml = $derived(isHtmlFile(activeFile?.fileName));
  const markdownView = $derived(
    activeFile && (activeFileIsMarkdown || activeFileIsHtml)
      ? (markdownViewByKey[activeFile.key] ?? 'raw')
      : 'raw'
  );
  const markdownPreviewShown = $derived(
    Boolean(showing && activeFile?.preview && activeFileIsMarkdown && markdownView === 'rendered')
  );
  const activePreview = $derived(previewOrPlaceholderForFile(activeFile));
  const activeFileMissing = $derived(
    Boolean(activeFile?.error && /(?:os error 2|No such file|not found)/i.test(activeFile.error))
  );
  const activeServerEnabled = $derived(
    languageServerEnabledForLanguage(activeFile?.language, appSettingsStore.settings.intelligence.languageServerEnabled)
  );
  const fullMode = $derived(
    !activeFileReadOnly && appSettingsStore.settings.intelligence.languageServers && activeServerEnabled === true
  );
  const activeLanguageServerRoot = $derived(
    showing && rootAvailable && activeProjectRoot && fullMode
      ? (parseRemoteWorkspacePath(activeProjectRoot)?.path ?? activeProjectRoot)
      : null
  );
  const languageIntelligenceTitle = $derived(
    describeLanguageIntelligenceTitle({
      projectRoot: activeProjectRoot, language: activeFile?.language,
      languageServersEnabled: appSettingsStore.settings.intelligence.languageServers, activeServerEnabled, fullMode
    })
  );

  const sessionIo = createEditorSessionIo({
    isDestroyed: () => destroyed,
    isBusy: () => closeActionBusy,
    isRootAvailable: () => rootAvailable,
    isReadOnly: (fileKey) => Boolean(codeEditorFileFor(fileKey)?.readOnlyReason),
    getDefaultTarget: () => target,
    getActiveProjectRoot: () => activeProjectRoot,
    isFullMode: () => fullMode,
    setImagePreview,
    setBinaryImageNote: (note) => { binaryImageNote = note; },
    onSyncIntelligence: syncIntelligenceWithActiveFile,
    onRefreshDiagnostics: () => { void loadDiagnosticsForActiveFile(); },
    onLspStatus: (status) => { languageServerStatus = status; languageServerGate.setState(readLanguageServerState(status)); }
  });

  async function loadDiagnosticsForActiveFile(): Promise<void> {
    const file = activeCodeEditorFile();
    if (!file || file.readOnlyReason || !fullMode) return;
    const key = file.key;
    const items = await codeEditorSourceIntelligence.loadActiveFileDiagnostics();
    if (!destroyed && codeEditorState.activeKey === key) diagnosticsByKey = { ...diagnosticsByKey, [key]: items };
  }

  function setMarkdownView(view: MarkdownView): void {
    const key = activeFile?.key;
    if (key) markdownViewByKey = { ...markdownViewByKey, [key]: view };
  }

  function releaseMarkdownView(fileKey: string): void {
    if (!markdownViewByKey[fileKey]) return;
    const { [fileKey]: _released, ...rest } = markdownViewByKey;
    markdownViewByKey = rest;
  }

  async function ensureCodeEditor(): Promise<void> {
    if (loadingEditorComponent || CodeEditor) return;
    loadingEditorComponent = true;
    try {
      const module = await import('./CodeMirrorSourceEditor.svelte');
      if (!destroyed) CodeEditor = module.default;
    } catch (error) {
      if (!destroyed) editorLoadError = `Could not start the code editor: ${error instanceof Error ? error.message : String(error)}`;
    } finally {
      loadingEditorComponent = false;
    }
  }

  async function loadMarkdownPreview(signal: AbortSignal): Promise<void> {
    try {
      const module = await import('./SourceMarkdownPreview.svelte');
      if (!signal.aborted && !destroyed) MarkdownPreview = module.default;
    } catch (error) {
      if (!signal.aborted && !destroyed) {
        editorLoadError = `Could not start the Markdown preview: ${error instanceof Error ? error.message : String(error)}`;
      }
    }
  }

  function syncIntelligenceWithActiveFile(): void {
    const file = activeCodeEditorFile();
    const effective = file?.target ?? target;
    const root =
      showing && rootAvailable && file && !file.readOnlyReason
        ? (targetCheckoutRoot(effective) || null)
        : null;
    codeEditorSourceIntelligence.setProjectTarget(root ? effective : null, root);
    codeEditorSourceIntelligence.setActivePreview(root ? (file?.preview ?? null) : null);
    if (file?.draftContent !== null && file?.draftContent !== undefined) {
      codeEditorSourceIntelligence.setDraftContent(file.draftContent);
    }
  }

  export function openTargetFile(args: {
    target: WorkbenchTarget | null;
    path: string;
    line?: number | null;
    tabId?: string | null;
    readOnly?: boolean;
    preview?: boolean;
    pin?: boolean;
  }): boolean {
    if (closeActionBusy || !rootAvailable || !args.path.trim()) return false;
    const effective = args.target ?? target;
    const targetKey = effective ? workbenchTargetKey(effective) : null;
    const root = targetCheckoutRoot(effective) || codeEditorState.projectRoot || sessionRoot;
    const record = recordForEditorPath(args.path, root);
    const fileKey = editorFileKey(targetKey, record.path);
    const outsideSession = Boolean(
      args.readOnly ||
        (sessionRoot && root && root.replace(/\/+$/, '') !== sessionRoot.replace(/\/+$/, ''))
    );
    const readOnlyReason = outsideSession ? (root || 'outside the session workspace') : null;
    if (
      typeof args.line === 'number' &&
      args.line > 0 &&
      (isMarkdownFile(record.fileName) || isHtmlFile(record.fileName))
    ) {
      markdownViewByKey = { ...markdownViewByKey, [fileKey]: 'raw' };
    }
    activateCodeEditor(root);
    const entry = openCodeEditorFile(record, {
      target: effective,
      targetKey,
      tabId: args.tabId,
      readOnlyReason,
      preview: args.preview,
      pin: args.pin
    });
    if (isMarkdownFile(entry.fileName) && !markdownViewByKey[entry.key]) {
      markdownViewByKey = { ...markdownViewByKey, [entry.key]: markdownPreviewDefault(entry.fileName, 'jump') };
    }
    if (typeof args.line === 'number' && args.line > 0) revealCodeEditorLine(entry.key, args.line);
    syncIntelligenceWithActiveFile();
    const missingImage = Boolean(rasterImageMimeType(entry.fileName)) && !imagePreviewsByKey[entry.key];
    if ((needsRead(entry) || missingImage) && effective) void sessionIo.readFile(entry.key, record, effective);
    return true;
  }

  async function saveActiveFile(): Promise<void> {
    if (closeActionBusy) return;
    const file = activeCodeEditorFile();
    if (file) await sessionIo.saveFile(file.key);
  }

  function unlockActiveFile(): void {
    const file = activeCodeEditorFile();
    if (!file?.preview) return;
    unlockCodeEditorFile(file.key);
    setCodeEditorFilePreview(file.key, file.preview, null, false, file.owner);
    syncIntelligenceWithActiveFile();
  }

  function updateActiveDraft(nextContent: string): void {
    if (closeActionBusy) return;
    const file = activeCodeEditorFile();
    if (!file || file.readOnlyReason) return;
    setCodeEditorFileDraft(file.key, nextContent);
    codeEditorSourceIntelligence.setDraftContent(nextContent);
  }

  function cleanupClosedFile(file: OpenEditorFile): void {
    sessionIo.fileIo.cancelRead(file.key);
    sessionIo.fileIo.cancelSave(file.key);
    releaseImagePreview(file.key);
    markdownScrollByKey.delete(file.key);
    releaseMarkdownView(file.key);
    const { [file.key]: _closed, ...rest } = diagnosticsByKey;
    diagnosticsByKey = rest;
    if (!codeEditorState.openFiles.some((item) => item.path === file.path)) {
      codeEditor?.disposeTabModel(file.path);
      const fileTarget = file.target ?? target;
      codeEditorSourceIntelligence.releasePreview(file.path, {
        root: targetCheckoutRoot(fileTarget) || activeProjectRoot, target: fileTarget, language: file.language, closeLspDocument: !file.readOnlyReason
      });
    }
    syncIntelligenceWithActiveFile();
  }

  function closeAllOpenEditorsNow(): void {
    for (const file of codeEditorState.openFiles) {
      const fileTarget = file.target ?? target;
      codeEditorSourceIntelligence.releasePreview(file.path, {
        root: targetCheckoutRoot(fileTarget) || activeProjectRoot, target: fileTarget, language: file.language, closeLspDocument: !file.readOnlyReason
      });
    }
    sessionIo.cancelBinaryRead();
    releaseImagePreview();
    sessionIo.fileIo.cancelAll();
    codeEditor?.disposeAllTabModels();
    resetCodeEditorState();
    markdownScrollByKey.clear();
    markdownViewByKey = {};
    diagnosticsByKey = {};
    onCloseAllEditorTabs?.();
  }

  function closeAllOpenEditors(): void {
    if (closeActionBusy) return;
    if (codeEditorState.openFiles.some((file) => file.dirty)) {
      closeRequest = { kind: 'all' };
      closeDialogOpen = true;
      return;
    }
    closeAllOpenEditorsNow();
  }

  async function confirmCloseSave(): Promise<void> {
    const request = closeRequest;
    if (!request) return;
    closeActionBusy = true;
    if (request.kind === 'file') {
      const saved = await sessionIo.saveFile(request.fileKey);
      closeActionBusy = false;
      closeDialogOpen = false;
      closeRequest = null;
      if (saved) {
        disposeCodeEditorTab(request.fileKey);
        if (request.tabId) onCloseTab?.(request.tabId);
      }
      return;
    }
    const allSaved = await saveAllDirtyEditorFiles((fileKey) => sessionIo.saveFile(fileKey));
    closeActionBusy = false;
    closeDialogOpen = false;
    closeRequest = null;
    if (allSaved) closeAllOpenEditorsNow();
  }

  function confirmCloseDiscard(): void {
    const request = closeRequest;
    closeDialogOpen = false;
    closeRequest = null;
    if (!request) return;
    if (request.kind === 'file') {
      disposeCodeEditorTab(request.fileKey);
      if (request.tabId) onCloseTab?.(request.tabId);
    } else {
      closeAllOpenEditorsNow();
    }
  }

  $effect(() => {
    const req = codeEditorState.closeTabRequest;
    if (!req || req.seq === lastHandledCloseSeq) return;
    lastHandledCloseSeq = req.seq;
    untrack(() => {
      clearCodeEditorCloseTabRequest();
      const file = codeEditorFileFor(req.path, req.target, req.tabId);
      if (file?.dirty) {
        closeRequest = { kind: 'file', fileKey: file.key, tabId: req.tabId };
        closeDialogOpen = true;
      } else {
        disposeCodeEditorTab(req.path, req.target, req.tabId);
        onCloseTab?.(req.tabId);
      }
    });
  });

  $effect(() => {
    if (!markdownPreviewShown || MarkdownPreview) return;
    const controller = new AbortController();
    void loadMarkdownPreview(controller.signal);
    return () => controller.abort();
  });

  $effect(() => {
    if (!showing || !codeEditorState.activeKey) return;
    const entry = activeCodeEditorFile();
    if (entry && !rasterImageMimeType(entry.fileName)) void ensureCodeEditor();
  });

  $effect(() => {
    publishLanguageIntelligenceBar({
      language: activeFile?.language ?? null,
      status: languageServerStatus,
      fullMode,
      busy: false,
      hasProject: Boolean(activeProjectRoot) && !activeFileReadOnly,
      title: languageIntelligenceTitle
    });
  });

  onMount(() => {
    const unsubscribeDispose = registerCodeEditorDisposeHook((closedFile) => {
      if (!destroyed) cleanupClosedFile(closedFile);
    });
    const unsubscribeOpen = onOpenFile((request: OpenFileRequest) => {
      openTargetFile({
        target: request.target ?? target,
        path: request.path,
        line: request.line,
        readOnly: request.readOnly,
        preview: request.preview,
        pin: request.pin
      });
    });
    const unsubscribeStatus = codeEditorSourceIntelligence.subscribeToLanguageServerStatus((status) => {
      if (activeFileReadOnly || !activeProjectRoot || !activeFile?.language) return;
      if (!statusMessageIsAboutThisFile(status, activeLanguageServerRoot ?? activeProjectRoot, activeFile.language)) return;
      const nextState = readLanguageServerState(status);
      languageServerStatus = status;
      languageServerGate.setState(nextState);
      if (nextState === 'ready') void loadDiagnosticsForActiveFile();
    });
    const unsubscribeRefs = codeEditorSourceIntelligence.subscribeToReferenceCountUpdates((path) => {
      if (!destroyed && codeEditorState.activePath === path) codeEditor?.refreshReferenceCounts();
    });
    return () => {
      destroyed = true;
      sessionIo.cancelBinaryRead();
      releaseImagePreview();
      sessionIo.fileIo.dispose();
      clearPendingCodeEditorOperations();
      languageServerGate.releaseAll();
      unsubscribeDispose();
      unsubscribeOpen();
      unsubscribeStatus();
      unsubscribeRefs();
      clearLanguageIntelligenceBar();
    };
  });
</script>

<div class="editor-panel">
  {#if !activeFile}
    <div class="editor-empty">
      <p class="empty-title">No file open</p>
      <p class="empty-hint">Open a file from the explorer or palette.</p>
    </div>
  {:else}
    <EditorBreadcrumbBar
      target={activeTarget}
      owner={activeFile.owner}
      projectRoot={activeProjectRoot}
      activePath={activeFile.path}
      activeRelativePath={activeFile.relativePath}
      {rootAvailable}
      dirty={activeFile.dirty}
      hasConflict={Boolean(activeFile.conflict)}
      readOnly={activeFileReadOnly}
      isMarkdown={activeFileIsMarkdown}
      isHtml={activeFileIsHtml}
      {markdownView}
      onSelectMarkdownView={setMarkdownView}
      onOpenRelativeFile={(rel) => activeTarget && workbenchNavigationStore.openFile({ target: activeTarget, path: rel })}
      onSaveActiveFile={() => void saveActiveFile()}
      onCloseAllOpenEditors={closeAllOpenEditors}
    />

    <div class="editor-canvas">
      <EditorCanvasBanners
        conflict={activeFile.conflict}
        readOnly={activeFileReadOnly}
        hasPreview={Boolean(activeFile.preview)}
        isImage={Boolean(activeImageMimeType)}
        error={activeFile.error}
        onReloadConflict={() => void sessionIo.reloadConflictedFile()}
        onOverwriteConflict={() => void sessionIo.overwriteConflictedFile()}
        onUnlockReadOnly={unlockActiveFile}
        onRetryRead={() => void sessionIo.readFile(activeFile.key, recordForEditorPath(activeFile.path, activeProjectRoot), activeTarget)}
      />

      {#if editorLoadError}
        <p class="canvas-message error">{editorLoadError}</p>
      {:else if activeFile.error && activeFileMissing}
        <p class="canvas-message">File no longer exists at {activeFile.path}</p>
      {:else if activeFile.error && !activeFile.preview}
        <div class="canvas-message error">
          <p>{activeFile.error}</p>
          <button type="button" class="retry" onclick={() => void sessionIo.readFile(activeFile.key, recordForEditorPath(activeFile.path, activeProjectRoot), activeTarget)}>
            Try again
          </button>
        </div>
      {:else if !rootAvailable}
        <p class="canvas-message">Checkout/Worktree deleted.</p>
      {:else if activeImageMimeType}
        {#if activeImagePreview}
          <div class="image-preview"><img src={activeImagePreview.url} alt={activeFile.fileName} /></div>
        {:else}
          <p class="canvas-message">{binaryImageNote ?? `Reading ${activeFile.fileName}…`}</p>
        {/if}
      {:else if showing && activeFile.preview && activeFileIsHtml && markdownView === 'rendered'}
        <iframe class="html-preview" title={`Preview of ${activeFile.fileName}`} sandbox="allow-scripts" srcdoc={activeFile.draftContent ?? activeFile.preview.content}></iframe>
      {:else if activePreview}
        <div class="code-editor-slot" class:behind-preview={markdownPreviewShown}>
          {#if CodeEditor}
            <CodeEditor
              bind:this={codeEditor}
              {...codeEditorSourceIntelligence.callbacks}
              onInlayHintLookup={activeFileReadOnly ? undefined : codeEditorSourceIntelligence.callbacks.onInlayHintLookup}
              onCodeActionLookup={fullMode && !activeFileReadOnly
                ? (req) => lookupEditorCodeActions(fullMode, activeFileReadOnly, req)
                : undefined}
              onWorkspaceEditAction={fullMode && !activeFileReadOnly
                ? (action) => applyEditorWorkspaceEdits(fullMode, action)
                : undefined}
              preview={activePreview}
              content={activeFile.draftContent ?? activeFile.preview?.content ?? ''}
              editable={rootAvailable && !activeFileReadOnly && !closeActionBusy}
              visible={showing}
              languageServerRoot={activeLanguageServerRoot}
              loading={activeFile.loading}
              targetLine={activeFile.targetLine}
              targetLineRequestId={activeFile.targetLineRequestId}
              externalDiagnostics={activeFileReadOnly ? NO_DIAGNOSTICS : (diagnosticsByKey[activeFile.key] ?? NO_DIAGNOSTICS)}
              {restoredViewStates}
              onExternalNavigation={activeFileReadOnly ? undefined : (req) => {
                if (!activeTarget) return;
                const rec = recordForEditorPath(req.path, activeProjectRoot);
                workbenchNavigationStore.openFile({ target: activeTarget, path: rec.relativePath, line: req.line });
              }}
              onContentChange={activeFileReadOnly ? undefined : updateActiveDraft}
              onRestoredViewStateConsumed={(path) => { delete restoredViewStates[path]; }}
              onSaveRequest={() => void saveActiveFile()}
              onSymbolsChange={(symbols: SourceSymbol[]) => setCodeEditorSymbols(symbols)}
            />
          {:else}
            <p class="canvas-message"><WorkingSpinner size={14} /> Starting the code editor…</p>
          {/if}
        </div>
        {#if markdownPreviewShown && activeFile.preview && MarkdownPreview}
          {#key activeFile.key}
            <MarkdownPreview
              path={activeFile.path}
              projectRoot={activeProjectRoot || null}
              content={activeFile.draftContent ?? activeFile.preview.content}
              fileName={activeFile.fileName}
              readOnly={activeFileReadOnly}
              scrollTop={markdownScrollByKey.get(activeFile.key) ?? 0}
              onScroll={(top) => { if (showing) markdownScrollByKey.set(activeFile.key, top); }}
              onChange={updateActiveDraft}
              onSave={() => void saveActiveFile()}
            />
          {/key}
        {:else if markdownPreviewShown}
          <p class="canvas-message">Starting the preview…</p>
        {/if}
      {:else}
        <p class="canvas-message"><WorkingSpinner size={14} /> Reading {activeFile.fileName}…</p>
      {/if}
    </div>

    <EditorStatusFooter
      language={activeFile.language}
      symbolCount={codeEditorState.symbols.length}
      readOnly={activeFileReadOnly}
      isImage={Boolean(activeImageMimeType)}
      saving={activeFile.saving}
      conflict={activeFile.conflict}
      dirty={activeFile.dirty}
    />
  {/if}
</div>

{#if closeRequest}
  <EditorUnsavedDialog
    open={closeDialogOpen}
    kind={closeRequest.kind}
    busy={closeActionBusy}
    {rootAvailable}
    onOpenChange={(open) => {
      closeDialogOpen = open;
      if (!open && !closeActionBusy) closeRequest = null;
    }}
    onSave={() => void confirmCloseSave()}
    onDiscard={confirmCloseDiscard}
  />
{/if}

<style>
  .editor-panel { display: flex; flex-direction: column; height: 100%; width: 100%; min-width: 0; overflow: hidden; color: var(--color-text); font-family: ui-sans-serif, -apple-system, system-ui, sans-serif; }
  .editor-empty { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 4px; height: 100%; color: var(--color-text-2); font-size: 13px; user-select: none; }
  .editor-empty p { margin: 0; }
  .empty-hint { color: var(--color-text-3); font-size: 12px; }
  .editor-canvas { position: relative; flex: 1 1 auto; min-height: 0; overflow: hidden; }
  .code-editor-slot { display: contents; }
  .code-editor-slot.behind-preview { position: absolute; inset: 0; display: block; visibility: hidden; }
  .canvas-message { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 8px; height: 100%; margin: 0; color: var(--color-text-2); font-size: 13px; text-align: center; padding: 0 16px; }
  .canvas-message p { margin: 0; }
  .canvas-message.error { color: var(--color-bad); }
  .image-preview { display: grid; width: 100%; height: 100%; min-width: 0; min-height: 0; overflow: auto; place-items: center; padding: 24px; background: repeating-conic-gradient(rgb(255 255 255 / 4%) 0% 25%, transparent 0% 50%) 0 0 / 16px 16px; }
  .image-preview img { display: block; max-width: 100%; max-height: 100%; object-fit: contain; }
  .html-preview { display: block; width: 100%; height: 100%; border: 0; background: #ffffff; }
  .retry { background: var(--color-elevated); border: 0; border-radius: 5px; color: var(--color-text-2); cursor: pointer; font-family: var(--font-mono); font-size: 12px; padding: 2px 7px; }
  .retry:hover { color: var(--color-text); background: var(--color-hover); }
</style>

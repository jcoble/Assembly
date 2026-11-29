<script lang="ts">
  /**
   * Single-instance CodeMirror 6 source editor component.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/CodeMirrorSourceEditor.svelte`,
   * delegating imperative view management to `codeMirrorViewController.ts`.
   */
  import { redo, undo } from '@codemirror/commands';
  import { selectSelectionMatches } from '@codemirror/search';
  import { onDestroy, onMount } from 'svelte';

  import { appSettingsStore } from '@/shared/config';
  import * as ContextMenu from '@/shared/ui/context-menu';
  import type { StoredEditorViewState } from '../lib/codeMirrorLifecycle';
  import {
    createCodeMirrorViewHost,
    type EditorContextMenuStatus
  } from '../lib/codeMirrorViewController';
  import type {
    SourceIntelligenceCallbacks,
    SourceLookupRequest
  } from '../model/codeEditorSourceIntelligence';
  import type {
    SourceCodeAction,
    SourceCodeActionLookupRequest,
    SourceDiagnostic,
    SourcePreview,
    SourceSymbol
  } from '../model/codeEditorTypes';

  interface Props extends Partial<SourceIntelligenceCallbacks> {
    preview: SourcePreview;
    content?: string;
    editable?: boolean;
    visible?: boolean;
    languageServerRoot?: string | null;
    externalDiagnostics?: SourceDiagnostic[];
    restoredViewStates?: Record<string, StoredEditorViewState>;
    loading?: boolean;
    targetLine?: number | null;
    targetLineRequestId?: number;
    onContentChange?: (content: string) => void;
    onCodeActionLookup?: (
      request: SourceCodeActionLookupRequest
    ) => SourceCodeAction[] | Promise<SourceCodeAction[] | null> | null | undefined;
    onWorkspaceEditAction?: (action: SourceCodeAction) => void | Promise<void>;
    onRestoredViewStateConsumed?: (path: string) => void;
    onExternalNavigation?: (request: {
      path: string;
      line: number;
      column: number;
    }) => void | Promise<void>;
    onSaveRequest?: () => void;
    onSymbolsChange?: (symbols: SourceSymbol[]) => void;
    onDotnetBuildRequest?: () => void | Promise<void>;
    onDotnetTestRequest?: () => void | Promise<void>;
  }

  let {
    preview,
    content,
    editable = false,
    visible = true,
    languageServerRoot = null,
    externalDiagnostics = [],
    restoredViewStates = {},
    loading = false,
    targetLine = null,
    targetLineRequestId = 0,
    onContentChange,
    onCodeActionLookup,
    onRestoredViewStateConsumed,
    onCompletionLookup,
    onDefinitionLookup,
    onExternalNavigation,
    onExternalPreviewLookup,
    onHoverLookup,
    onCodeLensAnchorLookup,
    onReferenceLookup,
    onReferenceCountLookup,
    onReferenceCountsOutOfDate,
    onSemanticTokensLookup,
    onSaveRequest,
    onSymbolsChange,
    onWorkspaceEditAction,
    onDotnetBuildRequest,
    onDotnetTestRequest
  }: Props = $props();

  let host: HTMLDivElement;
  let contextMenuOpen = $state(false);
  let editorMenuReferenceRequest: SourceLookupRequest | null = null;
  let editorMenuStatus = $state<EditorContextMenuStatus>({
    canUndo: false,
    canRedo: false,
    canCut: false,
    canCopy: false,
    canPaste: false,
    canSelectAll: false,
    canChangeOccurrences: false,
    canFormat: false,
    canRename: false,
    canDefinition: false,
    canReferences: false
  });

  const controller = createCodeMirrorViewHost({
    getPreview: () => preview,
    getContent: () => content ?? preview.content,
    isEditable: () => editable,
    isVisible: () => visible,
    getLanguageServerRoot: () => languageServerRoot,
    getExternalDiagnostics: () => externalDiagnostics,
    getRestoredViewStates: () => restoredViewStates,
    getAppearance: () => ({
      themeId: appSettingsStore.settings.appearance.themeId,
      editor: appSettingsStore.settings.editor
    }),
    onContentChange: (next) => onContentChange?.(next),
    onCodeActionLookup: (req) => onCodeActionLookup?.(req),
    onWorkspaceEditAction: (action) => onWorkspaceEditAction?.(action),
    onRestoredViewStateConsumed: (path) => onRestoredViewStateConsumed?.(path),
    onExternalNavigation: (req) => onExternalNavigation?.(req),
    onExternalPreviewLookup: async (record) =>
      onExternalPreviewLookup ? await onExternalPreviewLookup(record) : null,
    onCompletionLookup: async (req) =>
      onCompletionLookup ? await onCompletionLookup(req) : [],
    onDefinitionLookup: async (req) =>
      onDefinitionLookup ? await onDefinitionLookup(req) : [],
    onHoverLookup: async (req) => (onHoverLookup ? await onHoverLookup(req) : null),
    onCodeLensAnchorLookup: async (p) =>
      onCodeLensAnchorLookup ? await onCodeLensAnchorLookup(p) : null,
    onReferenceLookup: async (req) =>
      onReferenceLookup ? await onReferenceLookup(req) : [],
    onReferenceCountLookup: (req) =>
      onReferenceCountLookup ? onReferenceCountLookup(req) : null,
    onReferenceCountsOutOfDate: (path) => onReferenceCountsOutOfDate?.(path),
    onSemanticTokensLookup: async (p, signal) =>
      onSemanticTokensLookup ? await onSemanticTokensLookup(p, signal) : [],
    onSaveRequest: () => onSaveRequest?.(),
    onSymbolsChange: (symbols) => onSymbolsChange?.(symbols),
    onDotnetBuildRequest: () => onDotnetBuildRequest?.(),
    onDotnetTestRequest: () => onDotnetTestRequest?.(),
    onContextMenuStatus: (status, refRequest) => {
      editorMenuStatus = status;
      editorMenuReferenceRequest = refRequest;
    }
  });

  export function captureViewStates(paths: readonly string[]): Record<string, StoredEditorViewState> {
    return controller.captureViewStates(paths);
  }
  export function disposeTabModel(path: string): boolean {
    return controller.disposeTabModel(path);
  }
  export function disposeAllTabModels(): void {
    controller.disposeAllTabModels();
  }
  export function refreshReferenceCounts(): void {
    controller.refreshReferenceCounts();
  }
  export function releaseSessionResources(): void {
    controller.releaseSessionResources();
  }

  $effect(() => {
    const path = preview.path;
    if (path !== controller.getCurrentPath()) controller.showFile();
  });

  $effect(() => {
    controller.syncExternalContent(content ?? preview.content, preview.revision);
  });

  $effect(() => {
    void editable;
    controller.syncEditable();
  });

  $effect(() => {
    void visible;
    void languageServerRoot;
    void onSemanticTokensLookup;
    void preview.path;
    void preview.language;
    controller.syncVisibilityAndLanguage();
  });

  $effect(() => {
    void visible;
    void appSettingsStore.settings.appearance.themeId;
    void appSettingsStore.settings.editor.fontFamily;
    void appSettingsStore.settings.editor.fontSize;
    void appSettingsStore.settings.editor.lineHeight;
    void appSettingsStore.settings.editor.fontLigatures;
    controller.syncTheme();
  });

  $effect(() => {
    void externalDiagnostics;
    controller.syncDiagnostics();
  });

  $effect(() => {
    void targetLineRequestId;
    controller.revealLine(targetLine, loading);
  });

  onMount(() => {
    controller.mount(host);
    controller.showFile();
    controller.revealLine(targetLine, loading);
  });

  onDestroy(() => {
    controller.destroy();
  });

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (event.key === 'Escape' && contextMenuOpen) contextMenuOpen = false;
  }
</script>

<svelte:window onkeydown={handleWindowKeyDown} />

<ContextMenu.Root bind:open={contextMenuOpen}>
  <ContextMenu.Trigger>
    {#snippet child({ props })}
      <div
        {...props}
        class="codemirror-host"
        bind:this={host}
        aria-label={`Editor for ${preview.fileName}`}
      ></div>
    {/snippet}
  </ContextMenu.Trigger>
  {#if contextMenuOpen}
    <ContextMenu.Portal>
      <div
        class="dismiss-backdrop"
        style="z-index: 249;"
        data-occludes-chat
        aria-hidden="true"
        onpointerdown={() => (contextMenuOpen = false)}
      ></div>
    </ContextMenu.Portal>
  {/if}
  <ContextMenu.Content side="left" class="w-[220px] z-[250] animate-none!" aria-label="Editor actions">
    <ContextMenu.Item disabled={!editorMenuStatus.canUndo} onSelect={() => controller.runCommand(undo)}>Undo</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canRedo} onSelect={() => controller.runCommand(redo)}>Redo</ContextMenu.Item>
    <ContextMenu.Separator />
    <ContextMenu.Item disabled={!editorMenuStatus.canCut} onSelect={() => void controller.cutSelection()}>Cut</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canCopy} onSelect={() => void controller.copySelection()}>Copy</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canPaste} onSelect={() => void controller.pasteClipboard()}>Paste</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canSelectAll} onSelect={() => controller.selectAll()}>Select All</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canChangeOccurrences} onSelect={() => controller.runCommand(selectSelectionMatches)}>Change All Occurrences</ContextMenu.Item>
    <ContextMenu.Separator />
    <ContextMenu.Item disabled={!editorMenuStatus.canFormat}>Format Document</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canRename}>Rename Symbol</ContextMenu.Item>
    <ContextMenu.Separator />
    <ContextMenu.Item disabled={!editorMenuStatus.canDefinition} onSelect={() => void controller.navigate('definition')}>Go to Definition</ContextMenu.Item>
    <ContextMenu.Item disabled={!editorMenuStatus.canReferences} onSelect={() => controller.peekReferences(editorMenuReferenceRequest)}>Peek References</ContextMenu.Item>
  </ContextMenu.Content>
</ContextMenu.Root>

<style>
  .codemirror-host {
    width: 100%;
    height: 100%;
    min-width: 0;
    min-height: 0;
    overflow: hidden;
    background: var(--color-surface, #17191e);
  }

  .codemirror-host :global(.cm-scroller) {
    scrollbar-width: thin;
    scrollbar-color: rgb(238 240 249 / 30%) transparent;
    scrollbar-gutter: stable;
  }

  .codemirror-host :global(.cm-scroller::-webkit-scrollbar) {
    width: 8px !important;
    height: 8px !important;
  }

  .codemirror-host :global(.cm-scroller::-webkit-scrollbar-thumb) {
    background-color: rgb(238 240 249 / 30%) !important;
    background-clip: padding-box;
    border: 2px solid transparent;
    border-radius: var(--radius-pill);
  }

  .codemirror-host :global(.cm-scroller::-webkit-scrollbar-thumb:hover) {
    background-color: rgb(238 240 249 / 48%) !important;
  }

  :global(.cm-source-hover) {
    max-width: min(680px, 70vw);
    padding: 7px 9px;
    white-space: pre-wrap;
    font-family: var(--font-mono);
    font-size: 12px;
    line-height: 1.45;
  }

  :global(.cm-hover-range) {
    background: color-mix(in srgb, var(--color-accent) 18%, transparent);
  }

  .codemirror-host :global(.cm-matchingBracket) {
    color: #eaffc7 !important;
    background: rgb(184 255 90 / 22%) !important;
    outline: 1px solid #b8ff5a;
    border-radius: 2px;
    text-shadow: 0 0 7px rgb(184 255 90 / 85%);
  }

  .codemirror-host :global(.cm-nonmatchingBracket) {
    color: #fff0f3 !important;
    background: rgb(255 70 104 / 28%) !important;
    outline: 1px solid #ff4668;
    border-radius: 2px;
    text-shadow: 0 0 7px rgb(255 70 104 / 80%);
  }

  :global(.cm-code-actions) {
    display: grid;
    min-width: 240px;
    padding: 4px;
    border: 1px solid var(--color-border);
    border-radius: 6px;
    background: var(--color-elevated);
    box-shadow: var(--shadow-lg);
  }

  :global(.cm-code-actions button) {
    padding: 6px 8px;
    border: 0;
    border-radius: 4px;
    color: var(--color-text);
    background: transparent;
    text-align: left;
    font: inherit;
    cursor: pointer;
  }

  :global(.cm-code-actions button:hover),
  :global(.cm-code-actions button:focus-visible) {
    outline: none;
    background: var(--color-hover);
  }
</style>

/**
 * Imperative CodeMirror 6 view host for `CodeMirrorSourceEditor.svelte`.
 * Owns the single `EditorView` through `createCodeMirrorLifecycleHost`, its compartments,
 * semantic token / CodeLens refreshes, and deterministic teardown.
 */

import type { CompletionContext } from '@codemirror/autocomplete';
import { setDiagnostics } from '@codemirror/lint';
import { Compartment, EditorState, Transaction, type Extension } from '@codemirror/state';
import { EditorView } from '@codemirror/view';

import type { SourceIntelligenceCallbacks, SourceLookupRequest } from '../model/codeEditorSourceIntelligence';
import {
  extractSourceSemanticTokens,
  extractSourceSymbols,
  type SourceCodeAction,
  type SourceCodeActionLookupRequest,
  type SourceDiagnostic,
  type SourcePreview,
  type SourceSemanticToken,
  type SourceSymbol
} from '../model/codeEditorTypes';
import { codeMirrorCodeLens } from './codeMirrorCodeLens';
import {
  applyEditorCodeAction,
  computeEditorContextMenuStatus,
  copyEditorSelection,
  cutEditorSelection,
  navigateEditorSymbol,
  pasteEditorClipboard,
  peekEditorReferences,
  requestEditorCodeActions,
  runEditorCompletionSource,
  selectAllEditorContent,
  type EditorContextMenuStatus
} from './codeMirrorEditorActions';
import {
  createCodeActionMenuField,
  linePositionInState,
  mapExternalDiagnostics,
  setCodeActionMenu,
  symbolLookupRequestAt
} from './codeMirrorExtensions';
import { buildCodeMirrorExtensions } from './codeMirrorExtensionSet';
import { limitSavedEditorHistory } from './codeMirrorHistory';
import { loadCodeMirrorLanguage } from './codeMirrorLanguage';
import { createCodeMirrorLifecycleHost, type StoredEditorViewState } from './codeMirrorLifecycle';
import {
  semanticTokenDecorations,
  setCodeMirrorSemanticTokens
} from './codeMirrorSemanticTokens';
import {
  codeMirrorThemeForAppearance,
  loadCodeMirrorTheme,
  type CodeMirrorAppearance
} from './codeMirrorTheme';

export type { EditorContextMenuStatus };

export interface CodeMirrorHostBindings extends Partial<SourceIntelligenceCallbacks> {
  getPreview(): SourcePreview;
  getContent(): string;
  isEditable(): boolean;
  isVisible(): boolean;
  getLanguageServerRoot(): string | null;
  getExternalDiagnostics(): SourceDiagnostic[];
  getRestoredViewStates(): Record<string, StoredEditorViewState>;
  getAppearance(): { themeId: string; editor: CodeMirrorAppearance };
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
  onContextMenuStatus(status: EditorContextMenuStatus, refRequest: SourceLookupRequest | null): void;
}

export interface CodeMirrorViewHost {
  mount(parent: HTMLElement): void;
  destroy(): void;
  getCurrentPath(): string;
  showFile(): void;
  syncExternalContent(nextContent: string, revision: string): void;
  syncEditable(): void;
  syncVisibilityAndLanguage(): void;
  syncTheme(): void;
  syncDiagnostics(): void;
  revealLine(targetLine: number | null, loading: boolean): void;
  runCommand(command: (view: EditorView) => boolean): void;
  navigate(kind: 'definition' | 'references', position?: number): Promise<void>;
  peekReferences(capturedRequest?: SourceLookupRequest | null): void;
  copySelection(): Promise<void>;
  cutSelection(): Promise<void>;
  pasteClipboard(): Promise<void>;
  selectAll(): void;
  captureViewStates(paths: readonly string[]): Record<string, StoredEditorViewState>;
  disposeTabModel(path: string): boolean;
  disposeAllTabModels(): void;
  refreshReferenceCounts(): void;
  releaseSessionResources(): void;
}

export function createCodeMirrorViewHost(bindings: CodeMirrorHostBindings): CodeMirrorViewHost {
  const lifecycle = createCodeMirrorLifecycleHost<EditorView, EditorState>(24);
  const languageCompartment = new Compartment();
  const themeCompartment = new Compartment();
  const editingCompartment = new Compartment();
  const codeLensCompartment = new Compartment();

  let currentPath = '';
  let applyingContent = false;
  let shownRevision = '';
  let languageGeneration = 0;
  let requestedLanguageKey = '';
  let loadedLanguageKey = '';
  let themeGeneration = 0;
  let requestedThemeKey = '';
  let loadedThemeKey = '';
  let codeActionGeneration = 0;
  let codeLensGeneration = 0;
  let semanticTokenGeneration = 0;
  let semanticTokenStopController: AbortController | null = null;

  const activeView = (): EditorView | null => lifecycle.view;

  function themeKey(): string {
    const { themeId, editor } = bindings.getAppearance();
    return `${themeId}\0${editor.fontFamily}\0${editor.fontSize}\0${editor.lineHeight}\0${editor.fontLigatures}`;
  }

  function baseThemeExtension(): Extension {
    return codeMirrorThemeForAppearance(bindings.getAppearance().editor);
  }

  function editingExtensions(): Extension {
    const editable = bindings.isEditable();
    return [EditorState.readOnly.of(!editable), EditorView.editable.of(editable)];
  }

  function clearCodeActions(): void {
    codeActionGeneration += 1;
    activeView()?.dispatch({ effects: setCodeActionMenu.of(null) });
  }

  const codeActionMenuState = createCodeActionMenuField((editor, action) =>
    applyEditorCodeAction({
      editor,
      action,
      currentPath,
      clearCodeActions,
      onWorkspaceEditAction: bindings.onWorkspaceEditAction
    })
  );

  function clearCodeLens(): void {
    codeLensGeneration += 1;
    activeView()?.dispatch({ effects: codeLensCompartment.reconfigure([]) });
  }

  function configureCodeLens(): void {
    const view = activeView();
    const preview = bindings.getPreview();
    if (!view || !currentPath || currentPath !== preview.path) return;
    if (!bindings.isVisible() || !bindings.onReferenceLookup) {
      clearCodeLens();
      return;
    }
    const generation = ++codeLensGeneration;
    const extension = codeMirrorCodeLens({
      preview: { ...preview, content: view.state.doc.toString() },
      enabled: Boolean(
        bindings.getLanguageServerRoot() &&
          bindings.onCodeLensAnchorLookup &&
          bindings.onReferenceCountLookup
      ),
      onAnchorLookup: bindings.onCodeLensAnchorLookup,
      onCount: bindings.onReferenceCountLookup,
      onReferences: bindings.onReferenceLookup,
      onPreview: async (target) => {
        const currentView = activeView();
        const curPreview = bindings.getPreview();
        const targetPreview =
          target.path === curPreview.path && currentView
            ? { ...curPreview, content: currentView.state.doc.toString() }
            : await bindings.onExternalPreviewLookup?.(target);
        if (!targetPreview) return null;
        return {
          preview: targetPreview,
          extensions: [
            baseThemeExtension(),
            await loadCodeMirrorLanguage(targetPreview.language)
          ]
        };
      },
      onOpenReference: async (target) => {
        const currentView = activeView();
        const curPreview = bindings.getPreview();
        if (!currentView || generation !== codeLensGeneration || currentPath !== curPreview.path) {
          return;
        }
        if (target.path === curPreview.path) {
          const at = linePositionInState(currentView.state, target.line, target.column);
          currentView.dispatch({
            selection: { anchor: at },
            effects: EditorView.scrollIntoView(at, { y: 'center' })
          });
          currentView.focus();
        } else {
          await bindings.onExternalNavigation?.({
            path: target.path,
            line: target.line,
            column: target.column
          });
        }
      },
      onDotnetAction:
        bindings.onDotnetBuildRequest && bindings.onDotnetTestRequest
          ? (action) =>
              action === 'build'
                ? bindings.onDotnetBuildRequest?.()
                : bindings.onDotnetTestRequest?.()
          : undefined
    });
    view.dispatch({ effects: codeLensCompartment.reconfigure(extension) });
  }

  function replaceSemanticTokens(tokens: readonly SourceSemanticToken[]): void {
    const view = activeView();
    if (!view) return;
    view.dispatch({
      effects: setCodeMirrorSemanticTokens.of(semanticTokenDecorations(view.state, tokens))
    });
  }

  function clearSemanticTokens(): void {
    semanticTokenGeneration += 1;
    semanticTokenStopController?.abort();
    semanticTokenStopController = null;
    replaceSemanticTokens([]);
  }

  async function refreshSemanticTokens(): Promise<void> {
    const view = activeView();
    const preview = bindings.getPreview();
    if (!view || !bindings.isVisible() || !currentPath || currentPath !== preview.path) return;
    semanticTokenStopController?.abort();
    const stopController = new AbortController();
    semanticTokenStopController = stopController;
    const generation = ++semanticTokenGeneration;
    const path = currentPath;
    const text = view.state.doc.toString();
    const tokenPreview = { ...preview, content: text };

    replaceSemanticTokens(extractSourceSemanticTokens(tokenPreview, text));
    if (
      !bindings.getLanguageServerRoot() ||
      !bindings.onSemanticTokensLookup ||
      stopController.signal.aborted
    ) {
      return;
    }
    try {
      const tokens = await bindings.onSemanticTokensLookup(tokenPreview, stopController.signal);
      const currentView = activeView();
      if (
        stopController.signal.aborted ||
        !currentView ||
        generation !== semanticTokenGeneration ||
        currentPath !== path ||
        bindings.getPreview().path !== path ||
        currentView.state.doc.toString() !== text
      ) {
        return;
      }
      if (tokens.length > 0) replaceSemanticTokens(tokens);
    } catch {
      // Syntax-derived tokens remain active.
    }
  }

  function clearLanguageSupport(): void {
    languageGeneration += 1;
    requestedLanguageKey = '';
    loadedLanguageKey = '';
    activeView()?.dispatch({ effects: languageCompartment.reconfigure([]) });
  }

  async function loadVisibleLanguageSupport(): Promise<void> {
    const view = activeView();
    const preview = bindings.getPreview();
    if (!view || !bindings.isVisible() || !currentPath || currentPath !== preview.path) return;
    const path = currentPath;
    const languageId = preview.language;
    const key = `${path}\0${languageId}`;
    if (key === loadedLanguageKey || key === requestedLanguageKey) return;
    requestedLanguageKey = key;
    const generation = ++languageGeneration;
    try {
      const extension = await loadCodeMirrorLanguage(languageId);
      const currentView = activeView();
      const curPreview = bindings.getPreview();
      if (
        !currentView ||
        !bindings.isVisible() ||
        generation !== languageGeneration ||
        currentPath !== path ||
        curPreview.path !== path ||
        curPreview.language !== languageId
      ) {
        return;
      }
      requestedLanguageKey = '';
      loadedLanguageKey = key;
      currentView.dispatch({ effects: languageCompartment.reconfigure(extension) });
    } catch {
      if (generation === languageGeneration && requestedLanguageKey === key) requestedLanguageKey = '';
    }
  }

  function clearThemeSupport(): void {
    themeGeneration += 1;
    requestedThemeKey = '';
    loadedThemeKey = '';
    activeView()?.dispatch({ effects: themeCompartment.reconfigure(baseThemeExtension()) });
  }

  async function loadVisibleThemeSupport(): Promise<void> {
    const view = activeView();
    const preview = bindings.getPreview();
    if (!view || !bindings.isVisible() || !currentPath || currentPath !== preview.path) return;
    const { themeId, editor } = bindings.getAppearance();
    const key = themeKey();
    if (key === loadedThemeKey || key === requestedThemeKey) return;
    requestedThemeKey = key;
    const generation = ++themeGeneration;
    try {
      const extension = await loadCodeMirrorTheme(themeId, editor);
      const currentView = activeView();
      if (
        !currentView ||
        !bindings.isVisible() ||
        generation !== themeGeneration ||
        themeKey() !== key ||
        currentPath !== bindings.getPreview().path
      ) {
        return;
      }
      requestedThemeKey = '';
      loadedThemeKey = key;
      currentView.dispatch({ effects: themeCompartment.reconfigure(extension) });
    } catch {
      if (generation === themeGeneration && requestedThemeKey === key) requestedThemeKey = '';
    }
  }

  const navigate = (kind: 'definition' | 'references', position?: number): Promise<void> =>
    navigateEditorSymbol({
      kind,
      position,
      getView: activeView,
      getPreview: bindings.getPreview,
      getLanguageServerRoot: bindings.getLanguageServerRoot,
      onDefinitionLookup: bindings.onDefinitionLookup,
      onReferenceLookup: bindings.onReferenceLookup,
      onExternalNavigation: bindings.onExternalNavigation
    });

  const peekReferences = (capturedRequest?: SourceLookupRequest | null): void =>
    peekEditorReferences({
      capturedRequest,
      getView: activeView,
      getCurrentPath: () => currentPath,
      getPreview: bindings.getPreview,
      getLanguageServerRoot: bindings.getLanguageServerRoot,
      onReferenceLookup: bindings.onReferenceLookup
    });

  const completionSource = (context: CompletionContext) =>
    runEditorCompletionSource({
      context,
      filePath: bindings.getPreview().path,
      languageServerEnabled: Boolean(bindings.getLanguageServerRoot()),
      onCompletionLookup: bindings.onCompletionLookup
    });

  const editorExtensions: Extension[] = buildCodeMirrorExtensions({
    languageCompartment,
    themeCompartment,
    editingCompartment,
    codeLensCompartment,
    baseTheme: baseThemeExtension(),
    editingExtensions: editingExtensions(),
    codeActionMenuState,
    completionSource,
    lookupRequestAt: (state, pos) =>
      symbolLookupRequestAt(state, bindings.getPreview().path, Boolean(bindings.getLanguageServerRoot()), pos),
    lookupHover: async (req) => (await bindings.onHoverLookup?.(req)) ?? null,
    onSave: () => bindings.onSaveRequest?.(),
    onTriggerCodeActions: (editor) => {
      if (!bindings.getLanguageServerRoot() || !bindings.onCodeActionLookup) return false;
      void requestEditorCodeActions({
        editor,
        getView: activeView,
        getCurrentPath: () => currentPath,
        getLanguageServerRoot: bindings.getLanguageServerRoot,
        getGeneration: () => codeActionGeneration,
        clearCodeActions,
        onCodeActionLookup: bindings.onCodeActionLookup
      });
      return true;
    },
    onClearCodeActions: clearCodeActions,
    onNavigateDefinition: (position) => { void navigate('definition', position); },
    onPeekReferences: () => peekReferences(),
    onContextMenu: (event, editor) => {
      const result = computeEditorContextMenuStatus({
        editor,
        event,
        editable: bindings.isEditable(),
        filePath: bindings.getPreview().path,
        hasLanguageServer: Boolean(bindings.getLanguageServerRoot()),
        hasDefinitionLookup: Boolean(bindings.onDefinitionLookup),
        hasReferenceLookup: Boolean(bindings.onReferenceLookup)
      });
      bindings.onContextMenuStatus(result.status, result.refRequest);
    },
    onUpdate: (update) => {
      if (update.docChanged || update.selectionSet) codeActionGeneration += 1;
      if (!update.docChanged || applyingContent) return;
      const preview = bindings.getPreview();
      const next = update.state.doc.toString();
      semanticTokenGeneration += 1;
      semanticTokenStopController?.abort();
      semanticTokenStopController = null;
      replaceSemanticTokens(extractSourceSemanticTokens({ ...preview, content: next }, next));
      bindings.onContentChange?.(next);
      bindings.onSymbolsChange?.(extractSourceSymbols(preview, next));
      bindings.onReferenceCountsOutOfDate?.(preview.path);
    }
  });

  function rememberCurrentView(): void {
    const view = activeView();
    if (!view || !currentPath) return;
    lifecycle.retainState(currentPath, limitSavedEditorHistory(view.state, editorExtensions), currentPath);
    const selection = view.state.selection.main;
    lifecycle.rememberViewState(currentPath, {
      anchor: selection.anchor,
      head: selection.head,
      scrollTop: view.scrollDOM.scrollTop
    });
  }

  return {
    mount(parent: HTMLElement): void {
      lifecycle.mount(new EditorView({ parent, state: EditorState.create({ extensions: editorExtensions }) }));
    },
    destroy(): void {
      clearCodeLens();
      clearSemanticTokens();
      languageGeneration += 1;
      themeGeneration += 1;
      lifecycle.destroy();
    },
    getCurrentPath: () => currentPath,
    showFile(): void {
      const view = activeView();
      if (!view) return;
      rememberCurrentView();
      const preview = bindings.getPreview();
      currentPath = preview.path;
      const restored = bindings.getRestoredViewStates()[currentPath] ?? lifecycle.getViewState(currentPath) ?? null;
      const doc = bindings.getContent();
      const max = doc.length;
      let nextState = lifecycle.takeState(currentPath);
      if (!nextState || nextState.doc.toString() !== doc) {
        const sel = restored ?? nextState?.selection.main;
        nextState = EditorState.create({
          doc,
          selection: sel
            ? { anchor: Math.max(0, Math.min(max, sel.anchor)), head: Math.max(0, Math.min(max, sel.head)) }
            : undefined,
          extensions: editorExtensions
        });
      }
      applyingContent = true;
      view.setState(nextState);
      applyingContent = false;
      shownRevision = preview.revision;
      bindings.onSymbolsChange?.(extractSourceSymbols(preview, doc));
      view.dispatch(setDiagnostics(view.state, mapExternalDiagnostics(view.state, bindings.getExternalDiagnostics())));
      clearLanguageSupport();
      clearThemeSupport();
      void loadVisibleLanguageSupport();
      void loadVisibleThemeSupport();
      void refreshSemanticTokens();
      configureCodeLens();
      if (restored && currentPath === preview.path) {
        view.scrollDOM.scrollTop = restored.scrollTop;
        if (bindings.getRestoredViewStates()[currentPath]) bindings.onRestoredViewStateConsumed?.(currentPath);
      }
    },
    syncExternalContent(next: string, revision: string): void {
      const view = activeView();
      if (!view || bindings.getPreview().path !== currentPath) return;
      const isEdit = revision === shownRevision;
      shownRevision = revision;
      const current = view.state.doc.toString();
      if (current === next) return;
      let from = 0;
      const shorter = Math.min(current.length, next.length);
      while (from < shorter && current.charCodeAt(from) === next.charCodeAt(from)) from += 1;
      let same = 0;
      while (same < shorter - from && current.charCodeAt(current.length - 1 - same) === next.charCodeAt(next.length - 1 - same)) same += 1;
      applyingContent = true;
      view.dispatch({
        changes: { from, to: current.length - same, insert: next.slice(from, next.length - same) },
        annotations: Transaction.addToHistory.of(isEdit)
      });
      applyingContent = false;
    },
    syncEditable(): void {
      activeView()?.dispatch({ effects: editingCompartment.reconfigure(editingExtensions()) });
    },
    syncVisibilityAndLanguage(): void {
      if (bindings.isVisible()) { void loadVisibleLanguageSupport(); void refreshSemanticTokens(); }
      else { clearLanguageSupport(); clearSemanticTokens(); }
      if (activeView() && currentPath === bindings.getPreview().path) configureCodeLens();
    },
    syncTheme(): void {
      if (bindings.isVisible()) void loadVisibleThemeSupport();
      else clearThemeSupport();
    },
    syncDiagnostics(): void {
      const view = activeView();
      if (view) view.dispatch(setDiagnostics(view.state, mapExternalDiagnostics(view.state, bindings.getExternalDiagnostics())));
    },
    revealLine(targetLine: number | null, loading: boolean): void {
      const view = activeView();
      if (!view || loading || !targetLine || targetLine < 1) return;
      const position = linePositionInState(view.state, targetLine);
      view.dispatch({ selection: { anchor: position }, effects: EditorView.scrollIntoView(position, { y: 'center' }) });
    },
    runCommand(command: (view: EditorView) => boolean): void {
      const view = activeView();
      if (!view || !bindings.isEditable()) return;
      command(view);
      view.focus();
    },
    navigate,
    peekReferences,
    copySelection: () => copyEditorSelection(activeView),
    cutSelection: () => cutEditorSelection(activeView, bindings.isEditable),
    pasteClipboard: () => pasteEditorClipboard(activeView, bindings.isEditable),
    selectAll: () => selectAllEditorContent(activeView),
    captureViewStates: (paths) => { rememberCurrentView(); return lifecycle.captureViewStates(paths); },
    disposeTabModel(path: string): boolean {
      if (currentPath === path) { clearCodeLens(); clearSemanticTokens(); currentPath = ''; }
      return lifecycle.disposeTab(path);
    },
    disposeAllTabModels(): void { clearCodeLens(); clearSemanticTokens(); currentPath = ''; lifecycle.disposeAllTabs(); },
    refreshReferenceCounts: () => configureCodeLens(),
    releaseSessionResources(): void {
      clearLanguageSupport();
      clearCodeLens();
      clearSemanticTokens();
      currentPath = '';
      lifecycle.disposeAllTabs();
      const view = activeView();
      if (view) { applyingContent = true; view.setState(EditorState.create()); applyingContent = false; }
    }
  };
}

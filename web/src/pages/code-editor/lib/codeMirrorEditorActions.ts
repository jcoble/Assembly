/**
 * Editor clipboard, symbol navigation, peek references, code action application, and context-menu
 * status helpers for `codeMirrorViewController.ts`.
 */

import type { CompletionContext } from '@codemirror/autocomplete';
import { redoDepth, undoDepth } from '@codemirror/commands';
import { EditorView } from '@codemirror/view';

import type { SourceIntelligenceCallbacks, SourceLookupRequest } from '../model/codeEditorSourceIntelligence';
import type {
  SourceCodeAction,
  SourceCodeActionLookupRequest,
  SourcePreview
} from '../model/codeEditorTypes';
import { showCodeMirrorReferences } from './codeMirrorCodeLens';
import {
  codeActionDiagnosticsInState,
  linePositionInState,
  setCodeActionMenu,
  symbolLookupRequestAt
} from './codeMirrorExtensions';

export interface EditorContextMenuStatus {
  canUndo: boolean;
  canRedo: boolean;
  canCut: boolean;
  canCopy: boolean;
  canPaste: boolean;
  canSelectAll: boolean;
  canChangeOccurrences: boolean;
  canFormat: boolean;
  canRename: boolean;
  canDefinition: boolean;
  canReferences: boolean;
}

export async function copyEditorSelection(getView: () => EditorView | null): Promise<void> {
  const view = getView();
  if (!view) return;
  const { from, to } = view.state.selection.main;
  const selected = view.state.sliceDoc(from, to);
  if (selected) {
    try {
      await navigator.clipboard.writeText(selected);
    } catch {
      // Ignore clipboard denial in restricted webviews.
    }
  }
  getView()?.focus();
}

export async function cutEditorSelection(
  getView: () => EditorView | null,
  isEditable: () => boolean
): Promise<void> {
  const view = getView();
  if (!view || !isEditable()) return;
  const selection = view.state.selection.main;
  if (selection.empty) return;
  try {
    await navigator.clipboard.writeText(view.state.sliceDoc(selection.from, selection.to));
  } catch {
    // Ignore clipboard denial.
  }
  if (getView() !== view || !view.state.selection.main.eq(selection)) return;
  view.dispatch({ changes: { from: selection.from, to: selection.to } });
  view.focus();
}

export async function pasteEditorClipboard(
  getView: () => EditorView | null,
  isEditable: () => boolean
): Promise<void> {
  const view = getView();
  if (!view || !isEditable()) return;
  let text = '';
  try {
    text = await navigator.clipboard.readText();
  } catch {
    return;
  }
  const currentView = getView();
  if (!currentView || !isEditable() || !text) return;
  currentView.dispatch(currentView.state.replaceSelection(text));
  currentView.focus();
}

export function selectAllEditorContent(getView: () => EditorView | null): void {
  const view = getView();
  if (!view) return;
  view.dispatch({ selection: { anchor: 0, head: view.state.doc.length } });
  view.focus();
}

export function applyEditorCodeAction(args: {
  editor: EditorView;
  action: SourceCodeAction;
  currentPath: string;
  clearCodeActions: () => void;
  onWorkspaceEditAction?: (action: SourceCodeAction) => void | Promise<void>;
}): void {
  const { editor, action, currentPath, clearCodeActions, onWorkspaceEditAction } = args;
  const edits = action.files.find((file) => file.path === currentPath)?.edits ?? [];
  const changes = edits
    .map((edit) => ({
      from: linePositionInState(editor.state, edit.startLine, edit.startColumn),
      to: linePositionInState(editor.state, edit.endLine, edit.endColumn),
      insert: edit.newText
    }))
    .sort((left, right) => left.from - right.from || left.to - right.to);
  clearCodeActions();
  if (changes.length) editor.dispatch({ changes });
  if (action.files.some((file) => file.path !== currentPath && file.edits.length)) {
    void onWorkspaceEditAction?.(action);
  }
}

export async function requestEditorCodeActions(args: {
  editor: EditorView;
  getView: () => EditorView | null;
  getCurrentPath: () => string;
  getLanguageServerRoot: () => string | null;
  getGeneration: () => number;
  clearCodeActions: () => void;
  onCodeActionLookup?: (
    request: SourceCodeActionLookupRequest
  ) => SourceCodeAction[] | Promise<SourceCodeAction[] | null> | null | undefined;
}): Promise<void> {
  const root = args.getLanguageServerRoot();
  if (!args.onCodeActionLookup || !root) return;
  args.clearCodeActions();
  const generation = args.getGeneration();
  const path = args.getCurrentPath();
  const selection = args.editor.state.selection.main;
  const start = args.editor.state.doc.lineAt(selection.from);
  const end = args.editor.state.doc.lineAt(selection.to);
  const actions = await args.onCodeActionLookup({
    startLine: start.number,
    startColumn: selection.from - start.from + 1,
    endLine: end.number,
    endColumn: selection.to - end.from + 1,
    diagnostics: codeActionDiagnosticsInState(args.editor.state)
  });
  const view = args.getView();
  if (
    !view ||
    view !== args.editor ||
    !actions?.length ||
    generation !== args.getGeneration() ||
    args.getCurrentPath() !== path ||
    args.getLanguageServerRoot() !== root
  ) {
    return;
  }
  const applicable = actions.filter(
    (action) =>
      !action.disabledReason &&
      (action.kind.startsWith('quickfix') || action.kind.startsWith('refactor'))
  );
  if (!applicable.length) return;
  args.editor.dispatch({
    effects: setCodeActionMenu.of({ path, root, pos: selection.head, actions: applicable })
  });
}

export async function navigateEditorSymbol(args: {
  kind: 'definition' | 'references';
  position?: number;
  getView: () => EditorView | null;
  getPreview: () => SourcePreview;
  getLanguageServerRoot: () => string | null;
  onDefinitionLookup?: SourceIntelligenceCallbacks['onDefinitionLookup'];
  onReferenceLookup?: SourceIntelligenceCallbacks['onReferenceLookup'];
  onExternalNavigation?: (request: {
    path: string;
    line: number;
    column: number;
  }) => void | Promise<void>;
}): Promise<void> {
  const view = args.getView();
  if (!view) return;
  const request = symbolLookupRequestAt(
    view.state,
    args.getPreview().path,
    Boolean(args.getLanguageServerRoot()),
    args.position
  );
  if (!request) return;
  const targets =
    args.kind === 'definition'
      ? await args.onDefinitionLookup?.(request)
      : await args.onReferenceLookup?.(request);
  const target = targets?.[0];
  if (!target) return;
  if (target.path === args.getPreview().path) {
    const currentView = args.getView();
    if (!currentView) return;
    const at = linePositionInState(currentView.state, target.line, target.column);
    currentView.dispatch({
      selection: { anchor: at },
      effects: EditorView.scrollIntoView(at, { y: 'center' })
    });
    currentView.focus();
    return;
  }
  await args.onExternalNavigation?.({
    path: target.path,
    line: target.line,
    column: target.column
  });
}

export function peekEditorReferences(args: {
  capturedRequest?: SourceLookupRequest | null;
  getView: () => EditorView | null;
  getCurrentPath: () => string;
  getPreview: () => SourcePreview;
  getLanguageServerRoot: () => string | null;
  onReferenceLookup?: SourceIntelligenceCallbacks['onReferenceLookup'];
}): void {
  const view = args.getView();
  if (!view || !args.onReferenceLookup) return;
  const request =
    args.capturedRequest ??
    symbolLookupRequestAt(view.state, args.getPreview().path, Boolean(args.getLanguageServerRoot()));
  if (!request || args.getCurrentPath() !== args.getPreview().path) return;
  view.dispatch({ effects: showCodeMirrorReferences.of(request) });
  view.focus();
}

export function computeEditorContextMenuStatus(args: {
  editor: EditorView;
  event: MouseEvent;
  editable: boolean;
  filePath: string;
  hasLanguageServer: boolean;
  hasDefinitionLookup: boolean;
  hasReferenceLookup: boolean;
}): { status: EditorContextMenuStatus; refRequest: SourceLookupRequest | null } {
  const position = args.editor.posAtCoords({ x: args.event.clientX, y: args.event.clientY });
  const clickedSelection =
    position !== null &&
    args.editor.state.selection.ranges.some(
      (range) => !range.empty && position >= range.from && position <= range.to
    );
  if (position !== null && !clickedSelection) {
    args.editor.dispatch({ selection: { anchor: position } });
  }
  const hasSelection = args.editor.state.selection.ranges.some((range) => !range.empty);
  const refRequest = symbolLookupRequestAt(
    args.editor.state,
    args.filePath,
    args.hasLanguageServer
  );
  const hasSymbol = Boolean(refRequest);
  return {
    refRequest,
    status: {
      canUndo: args.editable && undoDepth(args.editor.state) > 0,
      canRedo: args.editable && redoDepth(args.editor.state) > 0,
      canCut: args.editable && hasSelection,
      canCopy: hasSelection,
      canPaste: args.editable,
      canSelectAll: args.editor.state.doc.length > 0,
      canChangeOccurrences:
        args.editable && hasSelection && args.editor.state.selection.ranges.length === 1,
      canFormat: false,
      canRename: false,
      canDefinition: hasSymbol && args.hasDefinitionLookup,
      canReferences: hasSymbol && args.hasReferenceLookup
    }
  };
}

export async function runEditorCompletionSource(args: {
  context: CompletionContext;
  filePath: string;
  languageServerEnabled: boolean;
  onCompletionLookup?: SourceIntelligenceCallbacks['onCompletionLookup'];
}) {
  if (!args.onCompletionLookup) return null;
  const word = args.context.matchBefore(/[\w$]*/);
  if (!word || (word.from === word.to && !args.context.explicit)) return null;
  const line = args.context.state.doc.lineAt(args.context.pos);
  const request = symbolLookupRequestAt(
    args.context.state,
    args.filePath,
    args.languageServerEnabled,
    args.context.pos
  ) ?? {
    symbolName: word.text,
    line: line.number,
    column: args.context.pos - line.from + 1,
    filePath: args.filePath,
    languageServerEnabled: args.languageServerEnabled
  };
  const items = await args.onCompletionLookup(request);
  if (!items?.length) return null;
  return {
    from: word.from,
    options: items.map((item) => ({
      label: item.label,
      detail: item.detail || undefined,
      apply: item.insertText || item.label,
      type: item.kind.toLowerCase()
    })),
    validFor: /^[\w$]*$/
  };
}


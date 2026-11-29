/**
 * CodeMirror 6 core extension bundle builder for `codeMirrorViewController.ts`.
 * Split out to keep `codeMirrorViewController.ts` well under the 600-line file cap.
 */

import { autocompletion, closeBrackets, type CompletionSource } from '@codemirror/autocomplete';
import { history } from '@codemirror/commands';
import {
  bracketMatching,
  codeFolding,
  defaultHighlightStyle,
  foldGutter,
  indentOnInput,
  syntaxHighlighting
} from '@codemirror/language';
import { lintGutter } from '@codemirror/lint';
import { highlightSelectionMatches } from '@codemirror/search';
import { Compartment, EditorState, type Extension, type StateField } from '@codemirror/state';
import {
  crosshairCursor,
  drawSelection,
  dropCursor,
  EditorView,
  highlightActiveLine,
  highlightActiveLineGutter,
  highlightSpecialChars,
  keymap,
  lineNumbers,
  rectangularSelection,
  type ViewUpdate
} from '@codemirror/view';

import type { SourceLookupRequest } from '../model/codeEditorSourceIntelligence';
import type { SourceLspHover } from '../model/codeEditorTypes';
import {
  createHoverTooltipExtensions,
  standardCodeMirrorKeymap,
  type CodeActionMenuPayload
} from './codeMirrorExtensions';
import { savedHistoryDepthLimit } from './codeMirrorHistory';
import { codeMirrorSemanticTokens } from './codeMirrorSemanticTokens';

export interface CodeMirrorExtensionSetArgs {
  languageCompartment: Compartment;
  themeCompartment: Compartment;
  editingCompartment: Compartment;
  codeLensCompartment: Compartment;
  baseTheme: Extension;
  editingExtensions: Extension;
  codeActionMenuState: StateField<CodeActionMenuPayload | null>;
  completionSource: CompletionSource;
  lookupRequestAt: (state: EditorState, pos: number) => SourceLookupRequest | null;
  lookupHover: (request: SourceLookupRequest) => Promise<SourceLspHover | null>;
  onSave: () => void;
  onTriggerCodeActions: (editor: EditorView) => boolean;
  onClearCodeActions: () => void;
  onNavigateDefinition: (position?: number) => void;
  onPeekReferences: () => void;
  onContextMenu: (event: MouseEvent, editor: EditorView) => void;
  onUpdate: (update: ViewUpdate) => void;
}

export function buildCodeMirrorExtensions(args: CodeMirrorExtensionSetArgs): Extension[] {
  return [
    keymap.of([
      { key: 'Mod-s', run: () => { args.onSave(); return true; } },
      { key: 'Mod-.', run: (editor) => args.onTriggerCodeActions(editor) },
      {
        key: 'Escape',
        run: (editor) => {
          if (editor.state.field(args.codeActionMenuState, false)) {
            args.onClearCodeActions();
            return true;
          }
          if (editor.state.selection.ranges.length < 2) return false;
          editor.dispatch({ selection: editor.state.selection.asSingle() });
          return true;
        }
      },
      { key: 'F12', run: () => { args.onNavigateDefinition(); return true; } },
      { key: 'Shift-F12', run: () => { args.onPeekReferences(); return true; } }
    ]),
    lineNumbers(),
    highlightActiveLineGutter(),
    highlightSpecialChars(),
    history({ minDepth: savedHistoryDepthLimit }),
    foldGutter(),
    codeFolding({ placeholderText: '⋯' }),
    drawSelection(),
    dropCursor(),
    EditorState.allowMultipleSelections.of(true),
    indentOnInput(),
    syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
    bracketMatching(),
    closeBrackets(),
    rectangularSelection(),
    crosshairCursor(),
    highlightActiveLine(),
    highlightSelectionMatches(),
    standardCodeMirrorKeymap,
    args.themeCompartment.of(args.baseTheme),
    lintGutter(),
    autocompletion({
      defaultKeymap: false,
      override: [args.completionSource],
      activateOnTypingDelay: 180
    }),
    createHoverTooltipExtensions(args.lookupRequestAt, args.lookupHover),
    args.languageCompartment.of([]),
    args.editingCompartment.of(args.editingExtensions),
    args.codeActionMenuState,
    args.codeLensCompartment.of([]),
    codeMirrorSemanticTokens,
    EditorView.domEventHandlers({
      contextmenu: (event, editor) => {
        args.onContextMenu(event, editor);
        return false;
      },
      mousedown: (event, editor) => {
        if (!(event.metaKey || event.ctrlKey) || event.button !== 0) return false;
        const position = editor.posAtCoords({ x: event.clientX, y: event.clientY });
        if (position === null) return false;
        event.preventDefault();
        args.onNavigateDefinition(position);
        return true;
      }
    }),
    EditorView.updateListener.of(args.onUpdate)
  ];
}

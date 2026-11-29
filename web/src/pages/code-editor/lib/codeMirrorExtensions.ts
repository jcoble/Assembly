/**
 * CodeMirror 6 helper extensions, keymaps, diagnostics mapping, and occlusion-aware
 * hover / code-action tooltips for `CodeMirrorSourceEditor.svelte`.
 */

import { closeBracketsKeymap, completionKeymap } from '@codemirror/autocomplete';
import { defaultKeymap, historyKeymap, indentWithTab } from '@codemirror/commands';
import { foldKeymap } from '@codemirror/language';
import { forEachDiagnostic, lintKeymap, type Diagnostic } from '@codemirror/lint';
import { searchKeymap } from '@codemirror/search';
import {
  EditorState,
  RangeSet,
  StateEffect,
  StateField,
  type Extension
} from '@codemirror/state';
import {
  Decoration,
  EditorView,
  hoverTooltip,
  keymap,
  showTooltip,
  type Tooltip
} from '@codemirror/view';

import type { SourceLookupRequest } from '../model/codeEditorSourceIntelligence';
import type {
  SourceCodeAction,
  SourceCodeActionDiagnostic,
  SourceDiagnostic,
  SourceLspHover
} from '../model/codeEditorTypes';

export type CodeActionMenuPayload = {
  path: string;
  root: string;
  pos: number;
  actions: SourceCodeAction[];
};

export const setCodeActionMenu = StateEffect.define<CodeActionMenuPayload | null>();

export const standardCodeMirrorKeymap: Extension = keymap.of([
  ...closeBracketsKeymap,
  ...defaultKeymap,
  ...searchKeymap,
  ...historyKeymap,
  ...foldKeymap,
  ...completionKeymap,
  ...lintKeymap,
  indentWithTab
]);

export function linePositionInState(state: EditorState, lineNumber: number, column = 1): number {
  const line = state.doc.line(Math.max(1, Math.min(lineNumber, state.doc.lines)));
  return Math.min(line.to, line.from + Math.max(0, column - 1));
}

export function symbolLookupRequestAt(
  state: EditorState,
  filePath: string,
  languageServerEnabled: boolean,
  position = state.selection.main.head
): SourceLookupRequest | null {
  const line = state.doc.lineAt(position);
  const offset = position - line.from;
  const text = line.text;
  let start = offset;
  let end = offset;
  while (start > 0 && /[\w$]/.test(text[start - 1])) start -= 1;
  while (end < text.length && /[\w$]/.test(text[end])) end += 1;
  const symbolName = text.slice(start, end);
  if (!symbolName) return null;
  return {
    symbolName,
    line: line.number,
    column: start + 1,
    filePath,
    languageServerEnabled
  };
}

export function mapExternalDiagnostics(
  state: EditorState,
  externalDiagnostics: readonly SourceDiagnostic[]
): Diagnostic[] {
  return externalDiagnostics.map((diagnostic) => {
    const from = linePositionInState(state, diagnostic.line, diagnostic.column);
    return {
      from,
      to: Math.min(state.doc.length, from + 1),
      severity: diagnostic.severity === 'hint' ? 'info' : diagnostic.severity,
      message: diagnostic.message,
      source: diagnostic.source
    };
  });
}

export function codeActionDiagnosticsInState(state: EditorState): SourceCodeActionDiagnostic[] {
  const selection = state.selection.main;
  const diagnostics: SourceCodeActionDiagnostic[] = [];
  forEachDiagnostic(state, (diagnostic, from, to) => {
    const intersects = selection.empty
      ? from <= selection.head && selection.head <= to
      : from <= selection.to && to >= selection.from;
    if (!intersects) return;
    const start = state.doc.lineAt(from);
    const end = state.doc.lineAt(to);
    diagnostics.push({
      severity: diagnostic.severity,
      message: diagnostic.message,
      startLine: start.number,
      startColumn: from - start.from + 1,
      endLine: end.number,
      endColumn: to - end.from + 1,
      source: diagnostic.source
    });
  });
  return diagnostics;
}

export function createCodeActionMenuField(
  onApply: (editor: EditorView, action: SourceCodeAction) => void
): StateField<CodeActionMenuPayload | null> {
  return StateField.define<CodeActionMenuPayload | null>({
    create: () => null,
    update(menu, transaction) {
      for (const effect of transaction.effects) {
        if (effect.is(setCodeActionMenu)) menu = effect.value;
      }
      return transaction.docChanged || !transaction.startState.selection.eq(transaction.newSelection)
        ? null
        : menu;
    },
    provide: (field) =>
      showTooltip.computeN([field], (state): readonly Tooltip[] => {
        const menu = state.field(field);
        if (!menu) return [];
        return [
          {
            pos: menu.pos,
            above: true,
            create: (editor) => {
              const dom = document.createElement('div');
              dom.className = 'cm-code-actions';
              dom.setAttribute('role', 'menu');
              dom.setAttribute('aria-label', 'Code actions');
              dom.setAttribute('data-occludes-chat', '');
              const listeners: Array<{
                button: HTMLButtonElement;
                preventMouseDown: (event: MouseEvent) => void;
                runAction: () => void;
              }> = [];
              for (const action of menu.actions) {
                const button = document.createElement('button');
                button.type = 'button';
                button.setAttribute('role', 'menuitem');
                button.textContent = action.title;
                const preventMouseDown = (event: MouseEvent): void => event.preventDefault();
                const runAction = (): void => onApply(editor, action);
                button.addEventListener('mousedown', preventMouseDown);
                button.addEventListener('click', runAction);
                listeners.push({ button, preventMouseDown, runAction });
                dom.append(button);
              }
              return {
                dom,
                destroy: () => {
                  for (const { button, preventMouseDown, runAction } of listeners) {
                    button.removeEventListener('mousedown', preventMouseDown);
                    button.removeEventListener('click', runAction);
                  }
                  listeners.length = 0;
                }
              };
            }
          }
        ];
      })
  });
}

export function createHoverTooltipExtensions(
  lookupRequest: (state: EditorState, position: number) => SourceLookupRequest | null,
  lookupHover: (request: SourceLookupRequest) => Promise<SourceLspHover | null>
): Extension {
  const hover = hoverTooltip(
    async (editor, position) => {
      const request = lookupRequest(editor.state, position);
      if (!request) return null;
      const answer = await lookupHover(request);
      if (!answer?.contents.length) return null;
      const line = editor.state.doc.lineAt(position);
      const start = line.from + Math.max(0, request.column - 1);
      return {
        pos: start,
        end: Math.min(line.to, start + request.symbolName.length),
        above: true,
        create: () => {
          const dom = document.createElement('div');
          dom.className = 'cm-source-hover';
          dom.setAttribute('data-occludes-chat', '');
          dom.textContent = answer.contents.join('\n');
          return { dom };
        }
      };
    },
    { hoverTime: 350, hideOnChange: true }
  );

  const hoverRange = EditorView.decorations.from(hover.active, (tooltips) => {
    const mark = Decoration.mark({ class: 'cm-hover-range' });
    return RangeSet.of(
      tooltips
        .filter((tooltip): tooltip is Tooltip & { end: number } => typeof tooltip.end === 'number')
        .map((tooltip) => mark.range(tooltip.pos, tooltip.end)),
      true
    );
  });

  return [hover, hoverRange];
}

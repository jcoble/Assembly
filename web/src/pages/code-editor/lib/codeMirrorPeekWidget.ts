/**
 * Inline Peek References widget rendered inside CodeMirror 6 CodeLens.
 * Split out of `codeMirrorCodeLens.ts` to stay well under the 600-line file cap.
 */

import { EditorState, type Extension } from '@codemirror/state';
import { Decoration, EditorView, WidgetType, lineNumbers } from '@codemirror/view';

import type { SourceLookupRequest } from '../model/codeEditorSourceIntelligence';
import type { SourcePreview, SourceReferenceTarget } from '../model/codeEditorTypes';

export interface PeekSource {
  target: SourceReferenceTarget;
  preview: SourcePreview;
  extensions: Extension[];
}

export class PeekWidget extends WidgetType {
  private previewView: EditorView | null = null;

  constructor(
    readonly request: SourceLookupRequest,
    readonly targets: SourceReferenceTarget[] | null,
    readonly selected: SourceReferenceTarget | null,
    readonly source: PeekSource | null | undefined,
    readonly viewportWidth: number,
    readonly select: (target: SourceReferenceTarget) => void,
    readonly open: (target: SourceReferenceTarget) => void,
    readonly close: () => void
  ) {
    super();
  }

  eq(other: PeekWidget): boolean {
    return (
      other.request === this.request &&
      other.targets === this.targets &&
      other.selected === this.selected &&
      other.source === this.source &&
      other.viewportWidth === this.viewportWidth
    );
  }

  toDOM(): HTMLElement {
    const panel = document.createElement('div');
    panel.className = 'cm-code-lens-peek';
    panel.style.width = `${this.viewportWidth}px`;
    panel.style.maxWidth = `${this.viewportWidth}px`;

    const header = document.createElement('div');
    header.className = 'cm-code-lens-peek-header';
    const heading = document.createElement('strong');
    const count = this.targets?.length ?? 0;
    heading.textContent =
      this.targets === null
        ? `Finding ${this.request.symbolName} references…`
        : `${this.request.symbolName} — Locations (${count})`;
    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'cm-code-lens-peek-close';
    close.title = 'Close Peek';
    close.setAttribute('aria-label', 'Close Peek');
    close.textContent = '×';
    close.onclick = this.close;
    header.append(heading, close);
    panel.append(header);

    if (this.targets === null || this.targets.length === 0) {
      const msg = document.createElement('div');
      msg.className = 'cm-code-lens-peek-message';
      msg.textContent =
        this.targets === null ? 'Asking the language server…' : 'No references found.';
      panel.append(msg);
      return panel;
    }

    const body = document.createElement('div');
    body.className = 'cm-code-lens-peek-body';
    const source = document.createElement('div');
    source.className = 'cm-code-lens-peek-source';

    if (this.source && this.selected && this.source.target === this.selected) {
      const allLines = this.source.preview.content.split(/\r\n|\r|\n/);
      const startLine = Math.max(1, this.selected.line - 8);
      const endLine = Math.min(allLines.length, this.selected.line + 12);
      const documentText = allLines.slice(startLine - 1, endLine).join('\n');
      const selectedLine = this.selected.line - startLine + 1;
      const previewState = EditorState.create({
        doc: documentText,
        extensions: [
          EditorState.readOnly.of(true),
          EditorView.editable.of(false),
          lineNumbers({ formatNumber: (line) => String(line + startLine - 1) }),
          ...this.source.extensions,
          EditorView.decorations.compute([], (state) =>
            Decoration.set([
              Decoration.line({ class: 'cm-code-lens-peek-active-line' }).range(
                state.doc.line(selectedLine).from
              )
            ])
          ),
          EditorView.theme({
            '&': { height: '100%' },
            '.cm-scroller': { overflow: 'auto' },
            '.cm-content': { padding: '6px 0 18px' },
            '.cm-line': { padding: '0 10px' }
          })
        ]
      });
      this.previewView = new EditorView({ state: previewState, parent: source });
      const at = this.previewView.state.doc.line(selectedLine).from;
      this.previewView.dispatch({ effects: EditorView.scrollIntoView(at, { y: 'center' }) });
    } else {
      source.textContent =
        this.source === null ? 'Source preview unavailable.' : 'Loading source preview…';
      source.classList.add('loading');
    }

    const locations = document.createElement('div');
    locations.className = 'cm-code-lens-peek-locations';
    const sourceLines = this.source?.preview.content.split(/\r\n|\r|\n/);
    const groups = new Map<string, SourceReferenceTarget[]>();
    for (const target of this.targets) {
      const group = groups.get(target.path) ?? [];
      group.push(target);
      groups.set(target.path, group);
    }
    for (const targets of groups.values()) {
      const group = document.createElement('section');
      const groupHeading = document.createElement('div');
      groupHeading.className = 'cm-code-lens-peek-group';
      const label = document.createElement('strong');
      label.textContent = targets[0].fileName || targets[0].relativePath || targets[0].path;
      const badge = document.createElement('span');
      badge.textContent = String(targets.length);
      groupHeading.append(label, badge);
      group.append(groupHeading);
      for (const target of targets) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'cm-code-lens-peek-location';
        button.classList.toggle('selected', target === this.selected);
        button.title = 'Select reference; double-click to open the file';
        const excerpt =
          this.source?.preview.path === target.path
            ? sourceLines?.[target.line - 1]?.trim()
            : target.excerpt.trim();
        button.textContent = excerpt || `Line ${target.line}`;
        button.onclick = () => this.select(target);
        button.ondblclick = () => this.open(target);
        group.append(button);
      }
      locations.append(group);
    }
    body.append(source, locations);
    panel.append(body);
    return panel;
  }

  ignoreEvent(): boolean {
    return true;
  }

  destroy(): void {
    this.previewView?.destroy();
    this.previewView = null;
  }
}

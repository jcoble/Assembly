/**
 * Core source-code domain types and pure syntax symbol/token extractors for `pages/code-editor/`.
 * Ported from `mac-command-bar/tauri-svelte-preview/src/lib/sourceData.ts`.
 */

export type SourceLanguage = string;

export interface SourceRecord {
  path: string;
  relativePath: string;
  fileName: string;
  language: SourceLanguage;
  byteCount: number;
}

export interface SourcePreview extends SourceRecord {
  content: string;
  lineCount: number;
  /** SHA-256 of the bytes read; a save must present the same revision. */
  revision: string;
  binary?: boolean;
}

export interface SourceDefinitionTarget extends SourceRecord {
  symbolName: string;
  kind: string;
  line: number;
  column: number;
  detail: string;
}

export interface SourceReferenceTarget extends SourceRecord {
  symbolName: string;
  line: number;
  column: number;
  excerpt: string;
}

export interface SourceReferenceCountResult {
  counts: Record<string, number>;
  approximate: boolean;
  scannedFiles: number;
  elapsedMs: number;
}

export type SourceDiagnosticSeverity = 'error' | 'warning' | 'info' | 'hint';

export interface SourceDiagnostic {
  severity: SourceDiagnosticSeverity;
  message: string;
  line: number;
  column: number;
  source?: string;
}

export interface SourceCodeActionDiagnostic {
  severity: SourceDiagnosticSeverity;
  message: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  source?: string;
}

export interface SourceCodeActionLookupRequest {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  diagnostics: SourceCodeActionDiagnostic[];
}

export interface SourceTextEdit {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  newText: string;
}

export interface SourceRenameFileEdit {
  path: string;
  relativePath: string;
  edits: SourceTextEdit[];
}

export interface SourceCodeAction {
  title: string;
  kind: string;
  isPreferred: boolean;
  disabledReason: string | null;
  files: SourceRenameFileEdit[];
}

export interface SourceLspHover {
  contents: string[];
}

export interface SourceCompletionItem {
  label: string;
  kind: string;
  detail: string;
  insertText: string;
}

export interface SourceDocumentHighlight {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  kind: 'text' | 'read' | 'write';
}

export interface SourceSignatureHelp {
  signatures: Array<{
    label: string;
    documentation: string;
    parameters: Array<{ label: string; documentation: string }>;
  }>;
  activeSignature: number;
  activeParameter: number;
}

export interface SourceInlayHint {
  label: string;
  tooltip: string;
  kind: 'type' | 'parameter' | 'other';
  line: number;
  column: number;
  paddingLeft: boolean;
  paddingRight: boolean;
}

export interface SourceSymbol {
  name: string;
  kind: string;
  line: number;
  column: number;
  detail: string;
}

export const sourceSemanticTokenLegend = {
  tokenTypes: [
    'namespace',
    'class',
    'interface',
    'type',
    'enum',
    'function',
    'method',
    'property',
    'variable',
    'parameter',
    'enumMember',
    'typeParameter',
    'keyword',
    'string',
    'number',
    'operator',
    'comment'
  ],
  tokenModifiers: []
} as const;

export type SourceSemanticTokenType = (typeof sourceSemanticTokenLegend.tokenTypes)[number];

export interface SourceSemanticToken {
  tokenType: SourceSemanticTokenType;
  line: number;
  startColumn: number;
  length: number;
}

export function normalizeEditorPath(path: string): string {
  return path.trim().replace(/\/+$/, '');
}

export function previewFromContent(record: SourceRecord, content: string, revision = ''): SourcePreview {
  return {
    ...record,
    content,
    lineCount: content.length === 0 ? 0 : content.split(/\r\n|\r|\n/).length,
    revision
  };
}

export function sourceSupportsLanguageIntelligence(language: SourceLanguage): boolean {
  return ['typescript', 'tsx', 'javascript', 'jsx', 'csharp', 'rust', 'svelte'].includes(language);
}

export function applySourceTextEdits(content: string, edits: SourceTextEdit[]): string {
  return [...edits]
    .sort((left, right) => {
      if (left.startLine !== right.startLine) return right.startLine - left.startLine;
      if (left.startColumn !== right.startColumn) return right.startColumn - left.startColumn;
      if (left.endLine !== right.endLine) return right.endLine - left.endLine;
      return right.endColumn - left.endColumn;
    })
    .reduce((nextContent, edit) => {
      const startOffset = sourceOffsetForLineColumn(nextContent, edit.startLine, edit.startColumn);
      const endOffset = sourceOffsetForLineColumn(nextContent, edit.endLine, edit.endColumn);
      if (startOffset > endOffset) return nextContent;
      return `${nextContent.slice(0, startOffset)}${edit.newText}${nextContent.slice(endOffset)}`;
    }, content);
}

function sourceOffsetForLineColumn(content: string, line: number, column: number): number {
  const targetLine = Math.max(1, Math.floor(line));
  const targetColumn = Math.max(1, Math.floor(column));
  let currentLine = 1;
  let lineStartOffset = 0;

  while (currentLine < targetLine) {
    const nextNewlineOffset = content.indexOf('\n', lineStartOffset);
    if (nextNewlineOffset < 0) return content.length;
    lineStartOffset = nextNewlineOffset + 1;
    currentLine += 1;
  }

  const nextNewlineOffset = content.indexOf('\n', lineStartOffset);
  const lineEndOffset = nextNewlineOffset < 0 ? content.length : nextNewlineOffset;
  return Math.min(lineStartOffset + targetColumn - 1, lineEndOffset);
}

export function extractSourceSymbols(preview: SourcePreview, content: string): SourceSymbol[] {
  switch (preview.language) {
    case 'typescript':
    case 'tsx':
    case 'javascript':
    case 'jsx':
      return extractTypeScriptSymbols(content);
    case 'csharp':
      return extractCSharpSymbols(content);
    default:
      return [];
  }
}

export function extractSourceSemanticTokens(
  preview: SourcePreview,
  content: string
): SourceSemanticToken[] {
  const lines = content.split(/\r\n|\r|\n/);
  return extractSourceSymbols(preview, content)
    .map((symbol): SourceSemanticToken | null => {
      const tokenType = semanticTokenTypeForSourceSymbol(symbol.kind);
      if (!tokenType) return null;
      const line = lines[symbol.line - 1] ?? '';
      const startIndex = line.lastIndexOf(symbol.name);
      if (startIndex < 0) return null;
      return {
        tokenType,
        line: symbol.line,
        startColumn: startIndex + 1,
        length: symbol.name.length
      };
    })
    .filter((token): token is SourceSemanticToken => token !== null)
    .sort((left, right) => left.line - right.line || left.startColumn - right.startColumn);
}

function semanticTokenTypeForSourceSymbol(kind: string): SourceSemanticTokenType | null {
  switch (kind) {
    case 'namespace':
    case 'class':
    case 'interface':
    case 'type':
    case 'enum':
    case 'function':
    case 'method':
      return kind;
    case 'constructor':
      return 'method';
    case 'property':
      return 'property';
    case 'constant':
    case 'variable':
      return 'variable';
    case 'record':
    case 'struct':
      return 'class';
    default:
      return null;
  }
}

function isControlFlowKeyword(value: string): boolean {
  return ['for', 'foreach', 'if', 'switch', 'while', 'catch'].includes(value);
}

function extractTypeScriptSymbols(content: string): SourceSymbol[] {
  const symbols: SourceSymbol[] = [];
  const lines = content.split(/\r\n|\r|\n/);

  lines.forEach((line, index) => {
    const trimmed = line.trim();
    const lineNumber = index + 1;
    const column = line.search(/\S/) + 1 || 1;

    const declaration =
      /^(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(class|interface|type|enum)\s+([A-Za-z_$][\w$]*)/.exec(
        trimmed
      );
    if (declaration) {
      symbols.push({ kind: declaration[1], name: declaration[2], line: lineNumber, column, detail: trimmed });
      return;
    }

    const fnDecl = /^(?:export\s+)?(?:async\s+)?function\s+([A-Za-z_$][\w$]*)\s*\(/.exec(trimmed);
    if (fnDecl) {
      symbols.push({ kind: 'function', name: fnDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const constDecl = /^(?:export\s+)?const\s+([A-Za-z_$][\w$]*)\s*=/.exec(trimmed);
    if (constDecl) {
      symbols.push({ kind: 'constant', name: constDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const methodDecl =
      /^(?:(?:public|private|protected|static|async|readonly|override)\s+)*([A-Za-z_$][\w$]*)\s*\(/.exec(
        trimmed
      );
    if (methodDecl && !isControlFlowKeyword(methodDecl[1])) {
      symbols.push({ kind: 'method', name: methodDecl[1], line: lineNumber, column, detail: trimmed });
    }
  });

  return symbols;
}

function extractCSharpSymbols(content: string): SourceSymbol[] {
  const symbols: SourceSymbol[] = [];
  const lines = content.split(/\r\n|\r|\n/);

  lines.forEach((line, index) => {
    const trimmed = line.trim();
    const lineNumber = index + 1;
    const column = line.search(/\S/) + 1 || 1;

    const nsDecl = /^namespace\s+([A-Za-z_][\w.]*);?/.exec(trimmed);
    if (nsDecl) {
      symbols.push({ kind: 'namespace', name: nsDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const typeDecl =
      /^(?:(?:public|private|protected|internal|sealed|abstract|static|partial)\s+)*(class|interface|record|enum)\s+([A-Za-z_][\w]*)/.exec(
        trimmed
      );
    if (typeDecl) {
      symbols.push({ kind: typeDecl[1], name: typeDecl[2], line: lineNumber, column, detail: trimmed });
      return;
    }

    const fieldDecl =
      /^(?:(?:public|private|protected|internal|static|readonly|const|volatile|required|new)\s+)+[\w<>,.?[\]\s]+\s+([A-Za-z_][\w]*)\s*(?:=|;)/.exec(
        trimmed
      );
    if (fieldDecl) {
      symbols.push({ kind: 'variable', name: fieldDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const ctorDecl =
      /^(?:(?:public|private|protected|internal|static|new)\s+)+([A-Z][A-Za-z_0-9]*)\s*\(/.exec(
        trimmed
      );
    if (ctorDecl) {
      symbols.push({ kind: 'constructor', name: ctorDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const propDecl =
      /^(?:(?:public|private|protected|internal|static|virtual|override|sealed|required|new)\s+)+[\w<>,.?[\]\s]+\s+([A-Za-z_][\w]*)\s*\{/.exec(
        trimmed
      );
    if (propDecl) {
      symbols.push({ kind: 'property', name: propDecl[1], line: lineNumber, column, detail: trimmed });
      return;
    }

    const methodDecl =
      /^(?:(?:public|private|protected|internal|static|async|virtual|override|sealed)\s+)+[\w<>,.?[\]\s]+\s+([A-Za-z_][\w]*)\s*\(/.exec(
        trimmed
      );
    if (methodDecl) {
      symbols.push({ kind: 'method', name: methodDecl[1], line: lineNumber, column, detail: trimmed });
    }
  });

  return symbols;
}

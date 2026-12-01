/**
 * Live `.NET` WebSocket RPC & push-topic client for Language Server Protocol (LSP),
 * C# Roslyn / TypeScript / Rust language servers, and per-file diagnostics (`pages/code-editor/`).
 * Passes `{ key }` superseding cancellation keys so rapid cursor/typing changes cancel stale requests cleanly.
 */

import { socketClient, type SourceTargetRouteOptions } from '@/shared/api';
import type { LanguageServerStatusMessage } from '../model/codeEditorLanguageServerStatus';
import type {
  SourceCodeAction,
  SourceCodeActionDiagnostic,
  SourceCompletionItem,
  SourceDefinitionTarget,
  SourceDiagnostic,
  SourceDocumentHighlight,
  SourceInlayHint,
  SourceLspHover,
  SourcePreview,
  SourceReferenceTarget,
  SourceSemanticToken,
  SourceSignatureHelp,
  SourceSymbol
} from '../model/codeEditorTypes';

export interface SourceLspStatusDto {
  language: string;
  languageID: string;
  available: boolean;
  serverName: string;
  command: string;
  args: string[];
  reason: string | null;
  state: string;
  detail: string | null;
}

export interface WarmLspResultDto {
  root: string;
  started: number;
  languages: string[];
}

export interface WorkspaceLanguageIntelligenceDto {
  root: string;
  enabled: boolean;
  runningServers: number;
  stoppedServers: number;
  serverPids: number[];
  message: string;
}

export interface CsharpLanguageServerStatusDto {
  root: string;
  available: boolean;
  running: boolean;
  hasProjectMarkers: boolean;
  serverName: string;
  state: string;
  detail: string | null;
  pid: number | null;
}

export interface SourceLspPreviewPayload {
  path: string;
  relativePath: string;
  fileName: string;
  language: string;
  byteCount: number;
  content: string;
  lineCount: number;
}

function previewPayload(preview: SourcePreview): SourceLspPreviewPayload {
  return {
    path: preview.path,
    relativePath: preview.relativePath,
    fileName: preview.fileName,
    language: preview.language,
    byteCount: preview.byteCount,
    content: preview.content,
    lineCount: preview.lineCount
  };
}

function routeArgs(options?: SourceTargetRouteOptions): Record<string, unknown> {
  return {
    ...(options?.machine ? { machine: options.machine } : {}),
    ...(options?.session ? { session: options.session } : {})
  };
}

export async function readSourceLspStatus(
  root: string,
  language: string,
  options: SourceTargetRouteOptions = {}
): Promise<SourceLspStatusDto> {
  return await socketClient.call<SourceLspStatusDto>(
    'sourceIntelligence',
    'lspStatus',
    { root, language, ...routeArgs(options) },
    { signal: options.signal, key: options.key ?? `lsp:status:${options.machine ?? 'local'}:${root}:${language}` }
  );
}

export async function warmSourceLspForRoot(
  root: string,
  options: SourceTargetRouteOptions & { language?: string } = {}
): Promise<WarmLspResultDto> {
  return await socketClient.call<WarmLspResultDto>(
    'sourceIntelligence',
    'warmLsp',
    {
      root,
      ...(options.language ? { language: options.language } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:warm:${options.machine ?? 'local'}:${root}` }
  );
}

export async function setWorkspaceLanguageIntelligence(
  root: string,
  enabled: boolean,
  language: string | null,
  options: SourceTargetRouteOptions = {}
): Promise<WorkspaceLanguageIntelligenceDto> {
  return await socketClient.call<WorkspaceLanguageIntelligenceDto>(
    'sourceIntelligence',
    'setWorkspaceLanguageIntelligence',
    { root, enabled, language, ...routeArgs(options) },
    { signal: options.signal }
  );
}

/** Subscribes to live pushed language-server status transitions on `/socket` (zero polling). */
export function subscribeLanguageServerStatusStream(
  listener: (status: LanguageServerStatusMessage) => void
): () => void {
  return socketClient.subscribe<LanguageServerStatusMessage>(
    'sourceIntelligence-lspStatus',
    (event) => {
      if (event.type === 'state') {
        for (const entry of event.items) {
          if (entry.item) listener(entry.item);
        }
      } else if (event.type === 'change' && event.item) {
        listener(event.item);
      }
    }
  );
}

export async function lookupSourceLspDefinitions(
  args: { root: string; preview: SourcePreview; line: number; column: number; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceDefinitionTarget[]> {
  return await socketClient.call<SourceDefinitionTarget[]>(
    'sourceIntelligence',
    'definitions',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:def:${args.preview.path}` }
  );
}

export async function lookupSourceLspReferences(
  args: { root: string; preview: SourcePreview; line: number; column: number; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceReferenceTarget[]> {
  return await socketClient.call<SourceReferenceTarget[]>(
    'sourceIntelligence',
    'references',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:ref:${args.preview.path}:${args.line}:${args.column}` }
  );
}

export async function lookupSourceLspHover(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceLspHover | null> {
  return await socketClient.call<SourceLspHover | null>(
    'sourceIntelligence',
    'hover',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:hover:${args.preview.path}` }
  );
}

export async function lookupSourceLspCompletions(
  args: { root: string; preview: SourcePreview; line: number; column: number; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceCompletionItem[]> {
  return await socketClient.call<SourceCompletionItem[]>(
    'sourceIntelligence',
    'completions',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:comp:${args.preview.path}` }
  );
}

export async function lookupSourceLspCodeActions(
  args: {
    root: string;
    preview: SourcePreview;
    startLine: number;
    startColumn: number;
    endLine: number;
    endColumn: number;
    diagnostics: SourceCodeActionDiagnostic[];
    limit?: number;
  },
  options: SourceTargetRouteOptions = {}
): Promise<SourceCodeAction[]> {
  return await socketClient.call<SourceCodeAction[]>(
    'sourceIntelligence',
    'codeActions',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      startLine: args.startLine,
      startColumn: args.startColumn,
      endLine: args.endLine,
      endColumn: args.endColumn,
      diagnostics: args.diagnostics,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:actions:${args.preview.path}` }
  );
}

export async function lookupSourceLspInlayHints(
  args: {
    root: string;
    preview: SourcePreview;
    startLine: number;
    startColumn: number;
    endLine: number;
    endColumn: number;
    limit?: number;
  },
  options: SourceTargetRouteOptions = {}
): Promise<SourceInlayHint[]> {
  return await socketClient.call<SourceInlayHint[]>(
    'sourceIntelligence',
    'inlayHints',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      startLine: args.startLine,
      startColumn: args.startColumn,
      endLine: args.endLine,
      endColumn: args.endColumn,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:inlay:${args.preview.path}` }
  );
}

export async function lookupSourceLspSemanticTokens(
  args: { root: string; preview: SourcePreview; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSemanticToken[]> {
  return await socketClient.call<SourceSemanticToken[]>(
    'sourceIntelligence',
    'semanticTokens',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: 1,
      column: 1,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:tokens:${args.preview.path}` }
  );
}

export async function lookupSourceLspDocumentSymbols(
  args: { root: string; language: string; path: string; content?: string },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSymbol[]> {
  return await socketClient.call<SourceSymbol[]>(
    'sourceIntelligence',
    'documentSymbols',
    {
      root: args.root,
      language: args.language,
      path: args.path,
      ...(args.content !== undefined ? { content: args.content } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:symbols:${args.path}` }
  );
}

export async function lookupSourceLspDocumentHighlights(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceDocumentHighlight[]> {
  return await socketClient.call<SourceDocumentHighlight[]>(
    'sourceIntelligence',
    'documentHighlights',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:hl:${args.preview.path}` }
  );
}

export async function lookupSourceLspSignatureHelp(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSignatureHelp | null> {
  return await socketClient.call<SourceSignatureHelp | null>(
    'sourceIntelligence',
    'signatureHelp',
    {
      root: args.root,
      preview: previewPayload(args.preview),
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:sig:${args.preview.path}` }
  );
}

export async function lookupSourceFileDiagnostics(
  args: { root: string; path: string; language?: string; content?: string },
  options: SourceTargetRouteOptions = {}
): Promise<SourceDiagnostic[]> {
  return await socketClient.call<SourceDiagnostic[]>(
    'sourceIntelligence',
    'fileDiagnostics',
    {
      root: args.root,
      path: args.path,
      ...(args.language ? { language: args.language } : {}),
      ...(args.content !== undefined ? { content: args.content } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:fileDiag:${args.path}` }
  );
}

export async function connectNativeCsharpLanguageServer(
  root: string,
  options: SourceTargetRouteOptions = {}
): Promise<CsharpLanguageServerStatusDto> {
  return await socketClient.call<CsharpLanguageServerStatusDto>(
    'sourceIntelligence',
    'csharpLanguageServer',
    { root, ...routeArgs(options) },
    { signal: options.signal, key: options.key ?? `lsp:csharp:${options.machine ?? 'local'}:${root}` }
  );
}

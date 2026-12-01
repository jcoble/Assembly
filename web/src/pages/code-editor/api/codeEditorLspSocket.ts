/**
 * Live `.NET` WebSocket RPC & push-topic client for Language Server Protocol (LSP),
 * C# Roslyn / TypeScript / Rust language servers, and per-file diagnostics (`pages/code-editor/`).
 * Passes `{ key }` superseding cancellation keys so rapid cursor/typing changes cancel stale requests cleanly.
 */

import { socketClient, type SourceTargetRouteOptions } from '@/shared/api';
import type { LanguageServerStatusMessage } from '../model/codeEditorLanguageServerStatus';
import {
  normalizeLspPath,
  normalizeLspPreview,
  type NormalizedLspPreviewPayload
} from '../model/codeEditorLspPath';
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

export type SourceLspPreviewPayload = NormalizedLspPreviewPayload;

function previewPayload(preview: SourcePreview): SourceLspPreviewPayload {
  return normalizeLspPreview(preview);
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
  const normalizedRoot = normalizeLspPath(root);
  return await socketClient.call<SourceLspStatusDto>(
    'sourceIntelligence',
    'lspStatus',
    { root: normalizedRoot, language, ...routeArgs(options) },
    {
      signal: options.signal,
      key: options.key ?? `lsp:status:${options.machine ?? 'local'}:${normalizedRoot}:${language}`
    }
  );
}

export async function warmSourceLspForRoot(
  root: string,
  options: SourceTargetRouteOptions & { language?: string } = {}
): Promise<WarmLspResultDto> {
  const normalizedRoot = normalizeLspPath(root);
  return await socketClient.call<WarmLspResultDto>(
    'sourceIntelligence',
    'warmLsp',
    {
      root: normalizedRoot,
      ...(options.language ? { language: options.language } : {}),
      ...routeArgs(options)
    },
    {
      signal: options.signal,
      key: options.key ?? `lsp:warm:${options.machine ?? 'local'}:${normalizedRoot}`
    }
  );
}

export async function setWorkspaceLanguageIntelligence(
  root: string,
  enabled: boolean,
  language: string | null,
  options: SourceTargetRouteOptions = {}
): Promise<WorkspaceLanguageIntelligenceDto> {
  const normalizedRoot = normalizeLspPath(root);
  return await socketClient.call<WorkspaceLanguageIntelligenceDto>(
    'sourceIntelligence',
    'setWorkspaceLanguageIntelligence',
    { root: normalizedRoot, enabled, language, ...routeArgs(options) },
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
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceDefinitionTarget[]>(
    'sourceIntelligence',
    'definitions',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:def:${preview.path}` }
  );
}

export async function lookupSourceLspReferences(
  args: { root: string; preview: SourcePreview; line: number; column: number; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceReferenceTarget[]> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceReferenceTarget[]>(
    'sourceIntelligence',
    'references',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:ref:${preview.path}:${args.line}:${args.column}` }
  );
}

export async function lookupSourceLspHover(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceLspHover | null> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceLspHover | null>(
    'sourceIntelligence',
    'hover',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:hover:${preview.path}` }
  );
}

export async function lookupSourceLspCompletions(
  args: { root: string; preview: SourcePreview; line: number; column: number; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceCompletionItem[]> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceCompletionItem[]>(
    'sourceIntelligence',
    'completions',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:comp:${preview.path}` }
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
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceCodeAction[]>(
    'sourceIntelligence',
    'codeActions',
    {
      root: normalizeLspPath(args.root),
      preview,
      startLine: args.startLine,
      startColumn: args.startColumn,
      endLine: args.endLine,
      endColumn: args.endColumn,
      diagnostics: args.diagnostics,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:actions:${preview.path}` }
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
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceInlayHint[]>(
    'sourceIntelligence',
    'inlayHints',
    {
      root: normalizeLspPath(args.root),
      preview,
      startLine: args.startLine,
      startColumn: args.startColumn,
      endLine: args.endLine,
      endColumn: args.endColumn,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:inlay:${preview.path}` }
  );
}

export async function lookupSourceLspSemanticTokens(
  args: { root: string; preview: SourcePreview; limit?: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSemanticToken[]> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceSemanticToken[]>(
    'sourceIntelligence',
    'semanticTokens',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: 1,
      column: 1,
      ...(args.limit !== undefined ? { limit: args.limit } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:tokens:${preview.path}` }
  );
}

export async function lookupSourceLspDocumentSymbols(
  args: { root: string; language: string; path: string; content?: string },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSymbol[]> {
  const path = normalizeLspPath(args.path);
  return await socketClient.call<SourceSymbol[]>(
    'sourceIntelligence',
    'documentSymbols',
    {
      root: normalizeLspPath(args.root),
      language: args.language,
      path,
      ...(args.content !== undefined ? { content: args.content } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:symbols:${path}` }
  );
}

export async function lookupSourceLspDocumentHighlights(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceDocumentHighlight[]> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceDocumentHighlight[]>(
    'sourceIntelligence',
    'documentHighlights',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:hl:${preview.path}` }
  );
}

export async function lookupSourceLspSignatureHelp(
  args: { root: string; preview: SourcePreview; line: number; column: number },
  options: SourceTargetRouteOptions = {}
): Promise<SourceSignatureHelp | null> {
  const preview = previewPayload(args.preview);
  return await socketClient.call<SourceSignatureHelp | null>(
    'sourceIntelligence',
    'signatureHelp',
    {
      root: normalizeLspPath(args.root),
      preview,
      line: args.line,
      column: args.column,
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:sig:${preview.path}` }
  );
}

export async function lookupSourceFileDiagnostics(
  args: { root: string; path: string; language?: string; content?: string },
  options: SourceTargetRouteOptions = {}
): Promise<SourceDiagnostic[]> {
  const path = normalizeLspPath(args.path);
  return await socketClient.call<SourceDiagnostic[]>(
    'sourceIntelligence',
    'fileDiagnostics',
    {
      root: normalizeLspPath(args.root),
      path,
      ...(args.language ? { language: args.language } : {}),
      ...(args.content !== undefined ? { content: args.content } : {}),
      ...routeArgs(options)
    },
    { signal: options.signal, key: options.key ?? `lsp:fileDiag:${path}` }
  );
}

export async function connectNativeCsharpLanguageServer(
  root: string,
  options: SourceTargetRouteOptions = {}
): Promise<CsharpLanguageServerStatusDto> {
  const normalizedRoot = normalizeLspPath(root);
  return await socketClient.call<CsharpLanguageServerStatusDto>(
    'sourceIntelligence',
    'csharpLanguageServer',
    { root: normalizedRoot, ...routeArgs(options) },
    {
      signal: options.signal,
      key: options.key ?? `lsp:csharp:${options.machine ?? 'local'}:${normalizedRoot}`
    }
  );
}

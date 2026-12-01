/**
 * Source intelligence service for the Code Editor (`pages/code-editor/`).
 *
 * Routes external Peek previews over `/socket/bulk` (`files/read`), LSP lookups over
 * live `.NET` `sourceIntelligence/*` RPCs with `{ key }` superseding cancellation,
 * reference counts through bounded project scans, and server status updates through the
 * `sourceIntelligence-lspStatus` push topic (zero polling).
 */

import {
  closeSourceDocument,
  fetchSourceReferenceCounts,
  setLanguageServersEnabled as callSetLanguageServersEnabled,
  type SourceTargetRouteOptions
} from '@/shared/api';
import { workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';
import {
  lookupSourceFileDiagnostics,
  lookupSourceLspCompletions,
  lookupSourceLspDefinitions,
  lookupSourceLspDocumentHighlights,
  lookupSourceLspDocumentSymbols,
  lookupSourceLspHover,
  lookupSourceLspInlayHints,
  lookupSourceLspReferences,
  lookupSourceLspSemanticTokens,
  lookupSourceLspSignatureHelp,
  subscribeLanguageServerStatusStream
} from '../api/codeEditorLspSocket';
import { readEditorFileOverSocket } from '../api/codeEditorSocket';
import { sourceRecordFromPath } from './codeEditorLanguage';
import type { LanguageServerStatusMessage } from './codeEditorLanguageServerStatus';
import { normalizeLspPath, normalizeLspRoot, resolveLspMachine } from './codeEditorLspPath';
import {
  createReferenceCountBatcher,
  createReferenceCountStore,
  type CodeLensCount
} from './codeEditorReferenceCountBatcher';
import {
  extractSourceSymbols,
  normalizeEditorPath,
  previewFromContent,
  sourceSupportsLanguageIntelligence,
  type SourceCompletionItem,
  type SourceDefinitionTarget,
  type SourceDiagnostic,
  type SourceDocumentHighlight,
  type SourceInlayHint,
  type SourceLspHover,
  type SourcePreview,
  type SourceRecord,
  type SourceReferenceTarget,
  type SourceSemanticToken,
  type SourceSignatureHelp,
  type SourceSymbol
} from './codeEditorTypes';

export interface SourceLookupRequest {
  symbolName: string;
  languageServerEnabled?: boolean;
  line: number;
  column: number;
  filePath?: string;
}

export interface SourceInlayHintRequest {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
}

export interface SourceIntelligenceCallbacks {
  onDefinitionLookup(request: SourceLookupRequest): Promise<SourceDefinitionTarget[]>;
  onReferenceLookup(request: SourceLookupRequest): Promise<SourceReferenceTarget[]>;
  onReferenceCountLookup(
    request: SourceLookupRequest
  ): CodeLensCount | null | Promise<CodeLensCount | null>;
  onCodeLensAnchorLookup(preview: SourcePreview): Promise<SourceSymbol[] | null>;
  onReferenceCountsOutOfDate(filePath: string): void;
  onExternalPreviewLookup(record: SourceRecord): Promise<SourcePreview | null>;
  onHoverLookup(request: SourceLookupRequest): Promise<SourceLspHover | null>;
  onCompletionLookup(request: SourceLookupRequest): Promise<SourceCompletionItem[]>;
  onDocumentHighlightLookup(request: SourceLookupRequest): Promise<SourceDocumentHighlight[]>;
  onSignatureHelpLookup(request: SourceLookupRequest): Promise<SourceSignatureHelp | null>;
  onInlayHintLookup(request: SourceInlayHintRequest): Promise<SourceInlayHint[]>;
  onSemanticTokensLookup(
    preview: SourcePreview,
    stopSignal?: AbortSignal
  ): Promise<SourceSemanticToken[]>;
}

export interface SourceIntelligence {
  dispose(): void;
  subscribeToLanguageServerStatus(
    listener: (status: LanguageServerStatusMessage) => void
  ): () => void;
  subscribeToReferenceCountUpdates(listener: (filePath: string) => void): () => void;
  setProjectTarget(target: WorkbenchTarget | null, projectRoot: string | null): void;
  setActivePreview(preview: SourcePreview | null): void;
  setDraftContent(content: string): void;
  invalidatePreview(path: string): void;
  releasePreview(
    path: string,
    options?: {
      root?: string | null;
      target?: WorkbenchTarget | null;
      language?: string | null;
      closeLspDocument?: boolean;
    }
  ): void;
  invalidateAllPreviews(): void;
  loadActiveFileDiagnostics(): Promise<SourceDiagnostic[]>;
  readonly projectRoot: string | null;
  readonly activeTarget: WorkbenchTarget | null;
  readonly callbacks: SourceIntelligenceCallbacks;
}

export const maxCodeLensSymbols = 120;
const codeLensReferenceCountCacheMs = 24 * 60 * 60 * 1_000;
const wholeProjectDrawer = '__project__';

export function createCodeEditorSourceIntelligence(): SourceIntelligence {
  let activeTarget: WorkbenchTarget | null = null;
  let projectRoot: string | null = null;
  let rawProjectRoot: string | null = null;
  let generation = 0;
  let activePreview: SourcePreview | null = null;
  let draftContent = '';
  const externalPreviewCache = new Map<string, SourcePreview>();
  const statusSubscribers = new Set<(status: LanguageServerStatusMessage) => void>();
  let unsubscribeStatusStream: (() => void) | null = null;
  const referenceCountSubscribers = new Set<(filePath: string) => void>();
  const countStore = createReferenceCountStore({ cacheMs: codeLensReferenceCountCacheMs });

  async function closeDocumentQuietly(
    root: string,
    path: string,
    options: SourceTargetRouteOptions & { language?: string }
  ): Promise<void> {
    try {
      await closeSourceDocument(root, path, options);
    } catch {
      // Non-fatal: tab is already closed.
    }
  }

  function routeOptions(signal?: AbortSignal): SourceTargetRouteOptions {
    const machine = resolveLspMachine(activeTarget?.machine, rawProjectRoot);
    const session = activeTarget ? workbenchTargetSessionField(activeTarget) : undefined;
    return { ...(machine ? { machine } : {}), ...(session ? { session } : {}), ...(signal ? { signal } : {}) };
  }

  const referenceBatcher = createReferenceCountBatcher({
    memory: countStore.drawer(() => projectRoot, wholeProjectDrawer),
    maxCount: 1_000,
    async countReferences(symbolNames) {
      if (!projectRoot) return null;
      return await fetchSourceReferenceCounts(projectRoot, symbolNames, {
        ...routeOptions(),
        path: activePreview?.path ? normalizeLspPath(activePreview.path) : undefined,
        deadlineMs: 1_500
      });
    }
  });

  function previewWithDraft(): SourcePreview | null {
    return activePreview ? { ...activePreview, content: draftContent } : null;
  }

  function rememberExternalPreview(path: string, preview: SourcePreview): void {
    externalPreviewCache.delete(path);
    externalPreviewCache.set(path, preview);
    while (externalPreviewCache.size > 32) {
      const oldest = externalPreviewCache.keys().next().value;
      if (oldest === undefined) break;
      externalPreviewCache.delete(oldest);
    }
  }

  function languageAvailable(): boolean {
    return activePreview ? sourceSupportsLanguageIntelligence(activePreview.language) : false;
  }

  async function tryLsp<T>(call: () => Promise<T>, fallback: T): Promise<T> {
    try {
      return await call();
    } catch {
      return fallback;
    }
  }

  async function loadExternalPreview(record: SourceRecord): Promise<SourcePreview | null> {
    const target = activeTarget;
    const root = projectRoot;
    const startGen = generation;
    const sourceRecord = sourceRecordFromPath(root, record.path);

    if (activePreview?.path === sourceRecord.path) {
      return previewFromContent(
        { ...sourceRecord, byteCount: new TextEncoder().encode(draftContent).length },
        draftContent,
        activePreview.revision
      );
    }

    const cached = externalPreviewCache.get(sourceRecord.path);
    if (cached) {
      rememberExternalPreview(sourceRecord.path, cached);
      return cached;
    }
    if (!target) return null;

    try {
      const result = await readEditorFileOverSocket({
        target,
        relativePath: sourceRecord.relativePath
      });
      if (startGen !== generation || result.binary) return null;
      const preview: SourcePreview = {
        ...sourceRecord,
        byteCount: result.size,
        content: result.content,
        lineCount: result.lineCount,
        revision: result.revision
      };
      rememberExternalPreview(sourceRecord.path, preview);
      return preview;
    } catch {
      return null;
    }
  }

  const callbacks: SourceIntelligenceCallbacks = {
    async onDefinitionLookup(request) {
      const preview = previewWithDraft();
      if (!request.symbolName.trim() || !preview || !projectRoot || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceLspDefinitions(
            { root: projectRoot!, preview, line: request.line, column: request.column, limit: 20 },
            routeOptions()
          ),
        []
      );
    },
    async onReferenceLookup(request) {
      const preview = previewWithDraft();
      if (!request.symbolName.trim() || !preview || !projectRoot || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceLspReferences(
            { root: projectRoot!, preview, line: request.line, column: request.column, limit: 50 },
            routeOptions()
          ),
        []
      );
    },
    async onReferenceCountLookup(request) {
      if (!request.symbolName.trim() || !activePreview || !projectRoot) return null;
      const filePath = normalizeEditorPath(activePreview.path);
      const cached = countStore.get(projectRoot, filePath, `${request.line}:${request.symbolName}`);
      if (cached) return cached;
      return await tryLsp(() => referenceBatcher.count(request.symbolName.trim()), null);
    },
    async onCodeLensAnchorLookup(asked) {
      if (!projectRoot || !activePreview) return null;
      if (normalizeEditorPath(asked.path) !== normalizeEditorPath(activePreview.path)) return null;
      if (!sourceSupportsLanguageIntelligence(activePreview.language)) return null;
      const lang = activePreview.language.toLowerCase();
      if (lang === 'csharp' || lang === 'c#') {
        return extractSourceSymbols(asked, asked.content).slice(0, maxCodeLensSymbols);
      }
      const lspSymbols = await tryLsp(
        () =>
          lookupSourceLspDocumentSymbols(
            { root: projectRoot!, language: asked.language, path: asked.path, content: asked.content },
            routeOptions()
          ),
        []
      );
      if (lspSymbols.length > 0) return lspSymbols.slice(0, maxCodeLensSymbols);
      return extractSourceSymbols(asked, asked.content).slice(0, maxCodeLensSymbols);
    },
    onReferenceCountsOutOfDate(filePath) {
      if (!filePath) return;
      countStore.forgetFile(projectRoot, normalizeEditorPath(filePath));
    },
    onExternalPreviewLookup: loadExternalPreview,
    async onHoverLookup(request) {
      const preview = previewWithDraft();
      if (!preview || !projectRoot || !languageAvailable()) return null;
      return await tryLsp(
        () =>
          lookupSourceLspHover(
            { root: projectRoot!, preview, line: request.line, column: request.column },
            routeOptions()
          ),
        null
      );
    },
    async onCompletionLookup(request) {
      const preview = previewWithDraft();
      if (!preview || !projectRoot || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceLspCompletions(
            { root: projectRoot!, preview, line: request.line, column: request.column, limit: 50 },
            routeOptions()
          ),
        []
      );
    },
    async onDocumentHighlightLookup(request) {
      const preview = previewWithDraft();
      if (!preview || !projectRoot || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceLspDocumentHighlights(
            { root: projectRoot!, preview, line: request.line, column: request.column },
            routeOptions()
          ),
        []
      );
    },
    async onSignatureHelpLookup(request) {
      const preview = previewWithDraft();
      if (!preview || !projectRoot || !languageAvailable()) return null;
      return await tryLsp(
        () =>
          lookupSourceLspSignatureHelp(
            { root: projectRoot!, preview, line: request.line, column: request.column },
            routeOptions()
          ),
        null
      );
    },
    async onInlayHintLookup(request) {
      const preview = previewWithDraft();
      if (!preview || !projectRoot || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceLspInlayHints(
            {
              root: projectRoot!,
              preview,
              startLine: request.startLine,
              startColumn: request.startColumn,
              endLine: request.endLine,
              endColumn: request.endColumn
            },
            routeOptions()
          ),
        []
      );
    },
    async onSemanticTokensLookup(preview, stopSignal) {
      if (stopSignal?.aborted || !projectRoot || !sourceSupportsLanguageIntelligence(preview.language)) {
        return [];
      }
      return await tryLsp(
        () => lookupSourceLspSemanticTokens({ root: projectRoot!, preview }, routeOptions(stopSignal)),
        []
      );
    }
  };

  return {
    dispose() {
      generation += 1;
      unsubscribeStatusStream?.();
      unsubscribeStatusStream = null;
      statusSubscribers.clear();
      referenceCountSubscribers.clear();
      externalPreviewCache.clear();
      referenceBatcher.forget();
      countStore.forgetEverything();
    },
    subscribeToLanguageServerStatus(listener) {
      statusSubscribers.add(listener);
      if (!unsubscribeStatusStream) {
        unsubscribeStatusStream = subscribeLanguageServerStatusStream((status) => {
          for (const subscriber of statusSubscribers) subscriber(status);
        });
      }
      return () => {
        statusSubscribers.delete(listener);
        if (statusSubscribers.size === 0) {
          unsubscribeStatusStream?.();
          unsubscribeStatusStream = null;
        }
      };
    },
    subscribeToReferenceCountUpdates(listener) {
      referenceCountSubscribers.add(listener);
      return () => {
        referenceCountSubscribers.delete(listener);
      };
    },
    setProjectTarget(nextTarget, nextRoot) {
      const normalized = normalizeLspRoot(nextRoot);
      if (normalized === projectRoot && activeTarget === nextTarget) return;
      generation += 1;
      activeTarget = nextTarget;
      rawProjectRoot = nextRoot && nextRoot.trim().length > 0 ? nextRoot : null;
      projectRoot = normalized;
      externalPreviewCache.clear();
      referenceBatcher.forget();
      countStore.forgetEverything();
    },
    setActivePreview(preview) {
      if (preview?.path !== activePreview?.path) countStore.forgetEverything();
      activePreview = preview;
      draftContent = preview?.content ?? '';
    },
    setDraftContent(content) {
      draftContent = content;
    },
    invalidatePreview(path) {
      externalPreviewCache.delete(path);
      countStore.forgetFile(projectRoot, normalizeEditorPath(path));
    },
    releasePreview(path, options) {
      externalPreviewCache.delete(path);
      if (!options?.closeLspDocument) return;
      const rawCloseRoot = options.root ?? rawProjectRoot ?? projectRoot ?? '';
      const closeRoot = normalizeLspRoot(normalizeEditorPath(rawCloseRoot));
      if (!closeRoot) return;
      const closePath = normalizeLspPath(path);
      const closeTarget = options.target ?? activeTarget;
      const machine = resolveLspMachine(closeTarget?.machine, rawCloseRoot);
      const session = closeTarget ? workbenchTargetSessionField(closeTarget) : undefined;
      void closeDocumentQuietly(closeRoot, closePath, {
        ...(options.language ? { language: options.language } : {}),
        ...(machine ? { machine } : {}),
        ...(session ? { session } : {})
      });
    },
    invalidateAllPreviews() {
      externalPreviewCache.clear();
      referenceBatcher.forget();
      countStore.forgetEverything();
    },
    async loadActiveFileDiagnostics() {
      const preview = previewWithDraft();
      if (!projectRoot || !preview || !languageAvailable()) return [];
      return await tryLsp(
        () =>
          lookupSourceFileDiagnostics(
            {
              root: projectRoot!,
              path: preview.path,
              language: preview.language,
              content: preview.content
            },
            routeOptions()
          ),
        []
      );
    },
    get projectRoot() {
      return projectRoot;
    },
    get activeTarget() {
      return activeTarget;
    },
    callbacks
  };
}

export const codeEditorSourceIntelligence = createCodeEditorSourceIntelligence();

export interface LanguageServerToggleResult {
  enabled: boolean;
  stoppedServers: number;
  message: string;
  supported: boolean;
}

export async function toggleLanguageServersEnabled(
  enabled: boolean
): Promise<LanguageServerToggleResult> {
  try {
    const result = await callSetLanguageServersEnabled(enabled);
    return {
      enabled: result.enabled,
      stoppedServers: result.stoppedServers,
      message: result.message,
      supported: true
    };
  } catch (error) {
    return {
      enabled: !enabled,
      stoppedServers: 0,
      supported: false,
      message: error instanceof Error ? error.message : String(error)
    };
  }
}

/**
 * Source intelligence service for the Code Editor (`pages/code-editor/`).
 *
 * Uses live `.NET` `files/read` for external Peek previews and routes LSP lookups
 * through the typed `backendGap()` functions in `codeEditorLspSocket.ts` +
 * `@/shared/api` (`fetchSourceDiagnostics`, `fetchSourceReferenceCounts`,
 * `setLanguageServersEnabled`), catching `BackendGapError` gracefully so editing
 * remains fast, silent, and error-free until `.NET` LSP RPCs land.
 */

import {
  BackendGapError,
  fetchSourceDiagnostics,
  fetchSourceReferenceCounts,
  setLanguageServersEnabled as callSetLanguageServersEnabled
} from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import {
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
import {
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
  releasePreview(path: string): void;
  invalidateAllPreviews(): void;
  loadActiveFileDiagnostics(): Promise<SourceDiagnostic[]>;
  readonly projectRoot: string | null;
  readonly callbacks: SourceIntelligenceCallbacks;
}

export const maxCodeLensSymbols = 120;
const codeLensReferenceCountCacheMs = 24 * 60 * 60 * 1_000;

export function createCodeEditorSourceIntelligence(): SourceIntelligence {
  let activeTarget: WorkbenchTarget | null = null;
  let projectRoot: string | null = null;
  let generation = 0;
  let activePreview: SourcePreview | null = null;
  let draftContent = '';
  const externalPreviewCache = new Map<string, SourcePreview>();
  const statusSubscribers = new Set<(status: LanguageServerStatusMessage) => void>();
  const referenceCountSubscribers = new Set<(filePath: string) => void>();
  const countStore = createReferenceCountStore({ cacheMs: codeLensReferenceCountCacheMs });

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
    } catch (error) {
      if (error instanceof BackendGapError) return fallback;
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
      if (!request.symbolName.trim() || !languageAvailable()) return [];
      return await tryLsp(lookupSourceLspDefinitions, []);
    },
    async onReferenceLookup(request) {
      if (!request.symbolName.trim() || !languageAvailable()) return [];
      return await tryLsp(lookupSourceLspReferences, []);
    },
    async onReferenceCountLookup(request) {
      if (!request.symbolName.trim() || !activePreview || !projectRoot) return null;
      const filePath = normalizeEditorPath(activePreview.path);
      const cached = countStore.get(projectRoot, filePath, `${request.line}:${request.symbolName}`);
      if (cached) return cached;
      return await tryLsp(
        async () => {
          await fetchSourceReferenceCounts(projectRoot!, activePreview!.path);
          return null;
        },
        null
      );
    },
    async onCodeLensAnchorLookup(asked) {
      if (!projectRoot || !activePreview) return null;
      if (normalizeEditorPath(asked.path) !== normalizeEditorPath(activePreview.path)) return null;
      if (!sourceSupportsLanguageIntelligence(activePreview.language)) return null;
      const lang = activePreview.language.toLowerCase();
      if (lang === 'csharp' || lang === 'c#') {
        return extractSourceSymbols(asked, asked.content).slice(0, maxCodeLensSymbols);
      }
      return await tryLsp(lookupSourceLspDocumentSymbols, null);
    },
    onReferenceCountsOutOfDate(filePath) {
      if (!filePath) return;
      countStore.forgetFile(projectRoot, normalizeEditorPath(filePath));
    },
    onExternalPreviewLookup: loadExternalPreview,
    async onHoverLookup() {
      if (!languageAvailable()) return null;
      return await tryLsp(lookupSourceLspHover, null);
    },
    async onCompletionLookup() {
      if (!languageAvailable()) return [];
      return await tryLsp(lookupSourceLspCompletions, []);
    },
    async onDocumentHighlightLookup() {
      if (!languageAvailable()) return [];
      return await tryLsp(lookupSourceLspDocumentHighlights, []);
    },
    async onSignatureHelpLookup() {
      if (!languageAvailable()) return null;
      return await tryLsp(lookupSourceLspSignatureHelp, null);
    },
    async onInlayHintLookup() {
      if (!languageAvailable()) return [];
      return await tryLsp(lookupSourceLspInlayHints, []);
    },
    async onSemanticTokensLookup(preview, stopSignal) {
      if (stopSignal?.aborted || !sourceSupportsLanguageIntelligence(preview.language)) return [];
      return await tryLsp(lookupSourceLspSemanticTokens, []);
    }
  };

  return {
    dispose() {
      generation += 1;
      statusSubscribers.clear();
      referenceCountSubscribers.clear();
      externalPreviewCache.clear();
      countStore.forgetEverything();
    },
    subscribeToLanguageServerStatus(listener) {
      statusSubscribers.add(listener);
      void tryLsp(subscribeLanguageServerStatusStream, undefined);
      return () => {
        statusSubscribers.delete(listener);
      };
    },
    subscribeToReferenceCountUpdates(listener) {
      referenceCountSubscribers.add(listener);
      return () => {
        referenceCountSubscribers.delete(listener);
      };
    },
    setProjectTarget(nextTarget, nextRoot) {
      const normalized = nextRoot && nextRoot.trim().length > 0 ? nextRoot : null;
      if (normalized === projectRoot && activeTarget === nextTarget) return;
      generation += 1;
      activeTarget = nextTarget;
      projectRoot = normalized;
      externalPreviewCache.clear();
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
    releasePreview(path) {
      externalPreviewCache.delete(path);
    },
    invalidateAllPreviews() {
      externalPreviewCache.clear();
      countStore.forgetEverything();
    },
    async loadActiveFileDiagnostics() {
      if (!projectRoot || !languageAvailable()) return [];
      return await tryLsp(async () => {
        await fetchSourceDiagnostics(projectRoot!);
        return [];
      }, []);
    },
    get projectRoot() {
      return projectRoot;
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
    await callSetLanguageServersEnabled(enabled);
    return { enabled, stoppedServers: 0, message: '', supported: true };
  } catch (error) {
    if (error instanceof BackendGapError) {
      return {
        enabled,
        stoppedServers: 0,
        supported: true,
        message: error.message
      };
    }
    return {
      enabled: !enabled,
      stoppedServers: 0,
      supported: false,
      message: error instanceof Error ? error.message : String(error)
    };
  }
}

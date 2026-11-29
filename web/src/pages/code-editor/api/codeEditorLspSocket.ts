/**
 * Typed `backendGap()` boundaries for Language Server Protocol (LSP) & C# Roslyn
 * operations not yet wired in `.NET`. Keeps 100% of the 1:1 editor UI and intelligence
 * wiring intact while giving `grep backendGap web/src` an exact follow-up catalog.
 */

import { backendGap } from '@/shared/api';

export async function readSourceLspStatus(_root: string, _language: string): Promise<never> {
  return backendGap('sourceIntelligence', 'lspStatus', 'shell/files/components/EditorPanel.svelte');
}

export async function warmSourceLspForRoot(_root: string): Promise<never> {
  return backendGap('sourceIntelligence', 'warmLsp', 'shell/files/components/EditorPanel.svelte');
}

export async function setWorkspaceLanguageIntelligence(
  _root: string,
  _enabled: boolean,
  _language: string | null
): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'setWorkspaceLanguageIntelligence',
    'shell/files/components/EditorPanel.svelte'
  );
}

export async function subscribeLanguageServerStatusStream(): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'lspStatusStream',
    'shell/files/editor/sourceIntelligence.ts'
  );
}

export async function lookupSourceLspDefinitions(): Promise<never> {
  return backendGap('sourceIntelligence', 'definitions', 'shell/files/editor/sourceIntelligence.ts');
}

export async function lookupSourceLspReferences(): Promise<never> {
  return backendGap('sourceIntelligence', 'references', 'shell/files/editor/sourceIntelligence.ts');
}

export async function lookupSourceLspHover(): Promise<never> {
  return backendGap('sourceIntelligence', 'hover', 'shell/files/editor/sourceIntelligence.ts');
}

export async function lookupSourceLspCompletions(): Promise<never> {
  return backendGap('sourceIntelligence', 'completions', 'shell/files/editor/sourceIntelligence.ts');
}

export async function lookupSourceLspCodeActions(): Promise<never> {
  return backendGap('sourceIntelligence', 'codeActions', 'shell/files/components/EditorPanel.svelte');
}

export async function lookupSourceLspInlayHints(): Promise<never> {
  return backendGap('sourceIntelligence', 'inlayHints', 'shell/files/editor/sourceIntelligence.ts');
}

export async function lookupSourceLspSemanticTokens(): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'semanticTokens',
    'shell/files/editor/sourceIntelligence.ts'
  );
}

export async function lookupSourceLspDocumentSymbols(): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'documentSymbols',
    'shell/files/editor/sourceIntelligence.ts'
  );
}

export async function lookupSourceLspDocumentHighlights(): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'documentHighlights',
    'shell/files/editor/sourceIntelligence.ts'
  );
}

export async function lookupSourceLspSignatureHelp(): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'signatureHelp',
    'shell/files/editor/sourceIntelligence.ts'
  );
}

export async function connectNativeCsharpLanguageServer(_root: string): Promise<never> {
  return backendGap(
    'sourceIntelligence',
    'csharpLanguageServer',
    'shell/files/editor/csharpLanguageClient.ts'
  );
}

/**
 * Pure normalization helpers ensuring `assembly-remote://<machine>/<path>` URIs
 * never leak into `.NET` `sourceIntelligence/*` LSP RPC payloads.
 */
import { parseRemoteWorkspacePath } from '../../../shared/lib/remoteWorkspacePaths.ts';
import type { SourcePreview } from './codeEditorTypes.ts';

export interface NormalizedLspPreviewPayload {
  path: string;
  relativePath: string;
  fileName: string;
  language: string;
  byteCount: number;
  content: string;
  lineCount: number;
}

export function normalizeLspPath(value: string): string {
  const trimmed = value.trim();
  if (!trimmed) return trimmed;
  return parseRemoteWorkspacePath(trimmed)?.path ?? trimmed;
}

export function normalizeLspRoot(value: string | null | undefined): string | null {
  if (!value) return null;
  const normalized = normalizeLspPath(value);
  return normalized.length > 0 ? normalized : null;
}

export function resolveLspMachine(
  targetMachine: string | null | undefined,
  rawRoot?: string | null
): string | undefined {
  if (targetMachine && targetMachine !== 'local') return targetMachine;
  if (rawRoot) {
    const parsed = parseRemoteWorkspacePath(rawRoot.trim());
    if (parsed && parsed.machine && parsed.machine !== 'local') return parsed.machine;
  }
  return undefined;
}

export function normalizeLspPreview(preview: SourcePreview): NormalizedLspPreviewPayload {
  return {
    path: normalizeLspPath(preview.path),
    relativePath: preview.relativePath,
    fileName: preview.fileName,
    language: preview.language,
    byteCount: preview.byteCount,
    content: preview.content,
    lineCount: preview.lineCount
  };
}

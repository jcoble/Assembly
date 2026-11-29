/**
 * Svelte 5 runes state for the Code Editor (`pages/code-editor/`).
 * Holds state only; IO lives in `codeEditorFileIo.ts` and `EditorPanel.svelte`.
 */

import type { FileOwnershipDto } from '@/shared/api';
import {
  activePathAfterClose,
  closeOpenFile,
  findOpenFile,
  openEditorFileFromRecord,
  patchOpenFile,
  revealLineInOpenFile,
  upsertOpenFile,
  type OpenEditorFile,
  type OpenEditorFileOptions
} from './codeEditorStoreOps';
import { sourceRecordFromPath } from './codeEditorLanguage';
import type { SourcePreview, SourceRecord, SourceSymbol } from './codeEditorTypes';

export type { OpenEditorFile } from './codeEditorStoreOps';

export const codeEditorState = $state<{
  activated: boolean;
  projectRoot: string | null;
  openFiles: OpenEditorFile[];
  activePath: string | null;
  symbols: SourceSymbol[];
  closeTabRequest: { seq: number; tabId: string; path: string } | null;
}>({
  activated: false,
  projectRoot: null,
  openFiles: [],
  activePath: null,
  symbols: [],
  closeTabRequest: null
});

let closeTabRequestSeq = 0;

export function activateCodeEditor(projectRoot?: string | null): void {
  codeEditorState.activated = true;
  if (projectRoot !== undefined) setCodeEditorProjectRoot(projectRoot);
}

export function setCodeEditorProjectRoot(projectRoot: string | null): void {
  codeEditorState.projectRoot =
    projectRoot && projectRoot.trim().length > 0 ? projectRoot : null;
}

export function activeCodeEditorFile(): OpenEditorFile | null {
  return codeEditorState.activePath
    ? findOpenFile(codeEditorState.openFiles, codeEditorState.activePath)
    : null;
}

export function codeEditorFileFor(path: string): OpenEditorFile | null {
  return findOpenFile(codeEditorState.openFiles, path);
}

export function isCodeEditorPathDirty(path?: string | null): boolean {
  if (!path) return false;
  return Boolean(findOpenFile(codeEditorState.openFiles, path)?.dirty);
}

export function requestCloseCodeEditorTab(tabId: string, path: string): void {
  closeTabRequestSeq += 1;
  codeEditorState.closeTabRequest = { seq: closeTabRequestSeq, tabId, path };
}

export function clearCodeEditorCloseTabRequest(): void {
  codeEditorState.closeTabRequest = null;
}

export function openCodeEditorFile(
  record: SourceRecord,
  options: OpenEditorFileOptions = {}
): OpenEditorFile {
  codeEditorState.openFiles = upsertOpenFile(codeEditorState.openFiles, record, options);
  const resolved = findOpenFile(codeEditorState.openFiles, record.path)!;
  codeEditorState.activePath = resolved.path;
  return resolved;
}

export function pinCodeEditorFile(path: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, { previewTab: false });
}

export function setActiveCodeEditorFile(path: string): void {
  const existing = findOpenFile(codeEditorState.openFiles, path);
  if (existing) codeEditorState.activePath = existing.path;
}

export function closeCodeEditorFile(path: string): void {
  const existing = findOpenFile(codeEditorState.openFiles, path);
  const resolvedPath = existing?.path ?? path;
  const previousActivePath = codeEditorState.activePath;
  const nextActivePath = activePathAfterClose(
    codeEditorState.openFiles,
    resolvedPath,
    previousActivePath
  );
  codeEditorState.openFiles = closeOpenFile(codeEditorState.openFiles, resolvedPath);
  codeEditorState.activePath = nextActivePath;
  if (nextActivePath !== previousActivePath) codeEditorState.symbols = [];
}

export function markCodeEditorFileLoading(path: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, {
    loading: true,
    error: null
  });
}

export function setCodeEditorFilePreview(
  path: string,
  preview: SourcePreview,
  committedContent: string | null = null,
  readOnly = false,
  owner?: FileOwnershipDto | null
): void {
  const file = codeEditorFileFor(path);
  const currentDraft = file?.draftContent ?? null;
  const retainedDraft = readOnly
    ? null
    : committedContent !== null && currentDraft === committedContent
      ? null
      : file?.dirty
        ? currentDraft
        : null;
  const conflict =
    !readOnly &&
    committedContent === null &&
    file?.dirty &&
    retainedDraft !== null &&
    retainedDraft !== preview.content &&
    (file.conflict !== null ||
      (file.preview
        ? file.preview.content !== preview.content
        : file.baseRevision !== null && file.baseRevision !== preview.revision))
      ? (file.conflict ?? 'File changed on disk while this draft has unsaved edits.')
      : null;

  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file?.path ?? path, {
    ...(owner !== undefined ? { owner } : {}),
    preview,
    draftContent: readOnly ? null : (retainedDraft ?? preview.content),
    dirty: !readOnly && retainedDraft !== null && retainedDraft !== preview.content,
    baseRevision: conflict ? (file?.baseRevision ?? null) : preview.revision,
    conflict,
    saving: false,
    loading: false,
    error: null
  });
}

export function clearCodeEditorFileLoading(path: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, { loading: false });
}

export function setCodeEditorFileDraft(path: string, content: string): void {
  const file = codeEditorFileFor(path);
  if (!file?.preview) return;
  if (file.draftContent === content) return;
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file.path, {
    draftContent: content,
    dirty: content !== file.preview.content,
    conflict: content !== file.preview.content ? file.conflict : null
  });
}

export function setCodeEditorFileSaving(path: string, saving: boolean): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, { saving });
}

export function setCodeEditorFileConflict(path: string, message: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, {
    conflict: message,
    saving: false,
    error: null
  });
}

export function discardCodeEditorFileDraft(path: string): void {
  const file = codeEditorFileFor(path);
  if (!file?.preview) return;
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file.path, {
    draftContent: file.preview.content,
    dirty: false,
    conflict: null,
    error: null
  });
}

export function clearCodeEditorFileConflict(path: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, { conflict: null });
}

export function setCodeEditorFileError(path: string, message: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, path, {
    loading: false,
    error: message
  });
}

export function revealCodeEditorLine(path: string, line: number | null): void {
  const existing = codeEditorFileFor(path);
  codeEditorState.openFiles = revealLineInOpenFile(
    codeEditorState.openFiles,
    existing?.path ?? path,
    line
  );
}

export function setCodeEditorSymbols(symbols: SourceSymbol[]): void {
  codeEditorState.symbols = symbols;
}

export function restoreCodeEditorFiles(
  files: readonly { path: string; draftContent?: string; baseRevision?: string }[],
  activePath: string | null = null
): void {
  codeEditorState.openFiles = files.map((file) => ({
    ...openEditorFileFromRecord(sourceRecordFromPath(codeEditorState.projectRoot, file.path)),
    draftContent: file.draftContent ?? null,
    dirty: file.draftContent !== undefined,
    baseRevision: file.baseRevision ?? null,
    conflict: null
  }));
  codeEditorState.activePath = codeEditorState.openFiles.some((file) => file.path === activePath)
    ? activePath
    : null;
  codeEditorState.symbols = [];
}

export function resetCodeEditorState(): void {
  codeEditorState.openFiles = [];
  codeEditorState.activePath = null;
  codeEditorState.symbols = [];
}

/**
 * Svelte 5 runes state for the Code Editor (`pages/code-editor/`).
 * Holds target-scoped open file buffers and disposal hooks so closing any tab
 * (clean, dirty-discarded, last, or background) disposes state immediately even
 * when `CodeEditorPage` is unmounted.
 */

import type { FileOwnershipDto } from '@/shared/api';
import { workbenchTargetKey, type WorkbenchTarget } from '@/shared/routing';
import { sourceRecordFromPath } from './codeEditorLanguage';
import {
  activeKeyAfterClose,
  clearPendingOpenFileOperations,
  closeOpenFile,
  editorFileKey,
  findOpenFile,
  openEditorFileFromRecord,
  patchOpenFile,
  revealLineInOpenFile,
  unlockOpenFile,
  upsertOpenFile,
  type OpenEditorFile,
  type OpenEditorFileOptions
} from './codeEditorStoreOps';
import type { SourcePreview, SourceRecord, SourceSymbol } from './codeEditorTypes';

export type { OpenEditorFile } from './codeEditorStoreOps';

export interface CloseTabRequest {
  seq: number;
  tabId: string;
  path: string;
  target?: WorkbenchTarget | null;
}

export const codeEditorState = $state<{
  activated: boolean;
  projectRoot: string | null;
  openFiles: OpenEditorFile[];
  activeKey: string | null;
  activePath: string | null;
  symbols: SourceSymbol[];
  closeTabRequest: CloseTabRequest | null;
}>({
  activated: false,
  projectRoot: null,
  openFiles: [],
  activeKey: null,
  activePath: null,
  symbols: [],
  closeTabRequest: null
});

let closeTabRequestSeq = 0;
const disposeHooks = new Set<(file: OpenEditorFile) => void>();

function targetKeyOf(target?: WorkbenchTarget | null): string | null {
  return target ? workbenchTargetKey(target) : null;
}

function syncActiveFile(nextKey: string | null): void {
  const next = nextKey ? findOpenFile(codeEditorState.openFiles, nextKey) : null;
  codeEditorState.activeKey = next?.key ?? null;
  codeEditorState.activePath = next?.path ?? null;
}

export function registerCodeEditorDisposeHook(hook: (file: OpenEditorFile) => void): () => void {
  disposeHooks.add(hook);
  return () => {
    disposeHooks.delete(hook);
  };
}

export function activateCodeEditor(projectRoot?: string | null): void {
  codeEditorState.activated = true;
  if (projectRoot !== undefined) setCodeEditorProjectRoot(projectRoot);
}

export function setCodeEditorProjectRoot(projectRoot: string | null): void {
  codeEditorState.projectRoot =
    projectRoot && projectRoot.trim().length > 0 ? projectRoot : null;
}

export function activeCodeEditorFile(): OpenEditorFile | null {
  return codeEditorState.activeKey
    ? findOpenFile(codeEditorState.openFiles, codeEditorState.activeKey)
    : null;
}

export function codeEditorFileFor(
  keyOrPath: string,
  target?: WorkbenchTarget | null,
  tabId?: string | null
): OpenEditorFile | null {
  return findOpenFile(codeEditorState.openFiles, keyOrPath, targetKeyOf(target), tabId);
}

export function isCodeEditorPathDirty(
  path?: string | null,
  target?: WorkbenchTarget | null,
  tabId?: string | null
): boolean {
  if (!path) return false;
  return Boolean(findOpenFile(codeEditorState.openFiles, path, targetKeyOf(target), tabId)?.dirty);
}

export function requestCloseCodeEditorTab(
  tabId: string,
  path: string,
  target?: WorkbenchTarget | null
): void {
  closeTabRequestSeq += 1;
  codeEditorState.closeTabRequest = { seq: closeTabRequestSeq, tabId, path, target };
}

export function clearCodeEditorCloseTabRequest(): void {
  codeEditorState.closeTabRequest = null;
}

export function openCodeEditorFile(
  record: SourceRecord,
  options: OpenEditorFileOptions = {}
): OpenEditorFile {
  const targetKey = options.targetKey ?? targetKeyOf(options.target);
  codeEditorState.openFiles = upsertOpenFile(codeEditorState.openFiles, record, {
    ...options,
    targetKey
  });
  const key = editorFileKey(targetKey, record.path);
  const resolved = findOpenFile(codeEditorState.openFiles, key, targetKey)!;
  syncActiveFile(resolved.key);
  return resolved;
}

export function pinCodeEditorFile(keyOrPath: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    previewTab: false
  });
}

export function setActiveCodeEditorFile(
  keyOrPath: string,
  target?: WorkbenchTarget | null
): void {
  const existing = findOpenFile(codeEditorState.openFiles, keyOrPath, targetKeyOf(target));
  if (existing) syncActiveFile(existing.key);
}

export function closeCodeEditorFile(
  keyOrPath: string,
  target?: WorkbenchTarget | null,
  tabId?: string | null
): OpenEditorFile | null {
  const existing = findOpenFile(codeEditorState.openFiles, keyOrPath, targetKeyOf(target), tabId);
  if (!existing) return null;
  const previousActiveKey = codeEditorState.activeKey;
  const nextActiveKey = activeKeyAfterClose(
    codeEditorState.openFiles,
    existing.key,
    previousActiveKey
  );
  codeEditorState.openFiles = closeOpenFile(codeEditorState.openFiles, existing.key);
  syncActiveFile(nextActiveKey);
  if (nextActiveKey !== previousActiveKey) codeEditorState.symbols = [];
  return existing;
}

/**
 * Synchronously disposes an open editor file (including when `CodeEditorPage` is
 * unmounted or about to unmount on last-tab close) and notifies mounted editor hooks.
 */
export function disposeCodeEditorTab(
  path: string,
  target?: WorkbenchTarget | null,
  tabId?: string | null
): boolean {
  const closed = closeCodeEditorFile(path, target, tabId);
  if (!closed) return false;
  for (const hook of disposeHooks) hook(closed);
  return true;
}

export function markCodeEditorFileLoading(keyOrPath: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    loading: true,
    error: null
  });
}

export function setCodeEditorFilePreview(
  keyOrPath: string,
  preview: SourcePreview,
  committedContent: string | null = null,
  readOnly = false,
  owner?: FileOwnershipDto | null
): void {
  const file = codeEditorFileFor(keyOrPath);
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

  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file?.key ?? keyOrPath, {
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

export function clearCodeEditorFileLoading(keyOrPath: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    loading: false
  });
}

export function clearPendingCodeEditorOperations(): void {
  codeEditorState.openFiles = clearPendingOpenFileOperations(codeEditorState.openFiles);
}

export function unlockCodeEditorFile(keyOrPath: string): void {
  codeEditorState.openFiles = unlockOpenFile(codeEditorState.openFiles, keyOrPath);
}

export function setCodeEditorFileDraft(keyOrPath: string, content: string): void {
  const file = codeEditorFileFor(keyOrPath);
  if (!file?.preview || file.draftContent === content) return;
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file.key, {
    draftContent: content,
    dirty: content !== file.preview.content,
    conflict: content !== file.preview.content ? file.conflict : null
  });
}

export function setCodeEditorFileSaving(keyOrPath: string, saving: boolean): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, { saving });
}

export function setCodeEditorFileConflict(keyOrPath: string, message: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    conflict: message,
    saving: false,
    error: null
  });
}

export function discardCodeEditorFileDraft(keyOrPath: string): void {
  const file = codeEditorFileFor(keyOrPath);
  if (!file?.preview) return;
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, file.key, {
    draftContent: file.preview.content,
    dirty: false,
    conflict: null,
    error: null
  });
}

export function clearCodeEditorFileConflict(keyOrPath: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    conflict: null
  });
}

export function setCodeEditorFileError(keyOrPath: string, message: string): void {
  codeEditorState.openFiles = patchOpenFile(codeEditorState.openFiles, keyOrPath, {
    loading: false,
    error: message
  });
}

export function revealCodeEditorLine(keyOrPath: string, line: number | null): void {
  const existing = codeEditorFileFor(keyOrPath);
  codeEditorState.openFiles = revealLineInOpenFile(
    codeEditorState.openFiles,
    existing?.key ?? keyOrPath,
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
  const matched = activePath ? findOpenFile(codeEditorState.openFiles, activePath) : null;
  syncActiveFile(matched?.key ?? null);
  codeEditorState.symbols = [];
}

export function resetCodeEditorState(): void {
  codeEditorState.openFiles = [];
  codeEditorState.activeKey = null;
  codeEditorState.activePath = null;
  codeEditorState.symbols = [];
}

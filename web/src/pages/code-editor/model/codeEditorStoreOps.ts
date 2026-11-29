/**
 * Pure open-file strip rules for `codeEditorStore.svelte.ts`.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/editor/editorStoreOps.ts`.
 */

import type { FileOwnershipDto } from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import type { SourceLanguage, SourcePreview, SourceRecord } from './codeEditorTypes';

export interface OpenEditorFile {
  /** Identity key (full path when root known, else relative path). */
  path: string;
  fileName: string;
  relativePath: string;
  language: SourceLanguage;
  target: WorkbenchTarget | null;
  owner: FileOwnershipDto | null;
  preview: SourcePreview | null;
  draftContent: string | null;
  dirty: boolean;
  baseRevision: string | null;
  previewTab: boolean;
  conflict: string | null;
  saving: boolean;
  loading: boolean;
  error: string | null;
  targetLine: number | null;
  targetLineRequestId: number;
}

export interface OpenEditorFilePatch {
  target?: WorkbenchTarget | null;
  owner?: FileOwnershipDto | null;
  preview?: SourcePreview | null;
  draftContent?: string | null;
  dirty?: boolean;
  baseRevision?: string | null;
  conflict?: string | null;
  saving?: boolean;
  loading?: boolean;
  error?: string | null;
  targetLine?: number | null;
  previewTab?: boolean;
}

export interface OpenEditorFileOptions {
  preview?: boolean;
  pin?: boolean;
  target?: WorkbenchTarget | null;
}

export function openEditorFileFromRecord(
  record: SourceRecord,
  target: WorkbenchTarget | null = null
): OpenEditorFile {
  return {
    path: record.path,
    fileName: record.fileName,
    relativePath: record.relativePath,
    language: record.language,
    target,
    owner: null,
    preview: null,
    draftContent: null,
    dirty: false,
    baseRevision: null,
    previewTab: false,
    conflict: null,
    saving: false,
    loading: false,
    error: null,
    targetLine: null,
    targetLineRequestId: 0
  };
}

export function findOpenFile(
  files: readonly OpenEditorFile[],
  path: string
): OpenEditorFile | null {
  return files.find((file) => file.path === path || file.relativePath === path) ?? null;
}

export function isFileOpen(files: readonly OpenEditorFile[], path: string): boolean {
  return findOpenFile(files, path) !== null;
}

export function upsertOpenFile(
  files: readonly OpenEditorFile[],
  record: SourceRecord,
  options: OpenEditorFileOptions = {}
): OpenEditorFile[] {
  const existing = findOpenFile(files, record.path);
  if (existing) {
    const patch: OpenEditorFilePatch = {};
    if (options.pin || !options.preview) patch.previewTab = false;
    if (options.target !== undefined) patch.target = options.target;
    return Object.keys(patch).length > 0 ? patchOpenFile(files, existing.path, patch) : [...files];
  }
  const entry = {
    ...openEditorFileFromRecord(record, options.target ?? null),
    previewTab: Boolean(options.preview && !options.pin)
  };
  if (!entry.previewTab) return [...files, entry];
  const previewIndex = files.findIndex((file) => file.previewTab);
  if (previewIndex < 0) return [...files, entry];
  return files.map((file, index) => (index === previewIndex ? entry : file));
}

export function patchOpenFile(
  files: readonly OpenEditorFile[],
  path: string,
  patch: OpenEditorFilePatch
): OpenEditorFile[] {
  const draftMutation = patch.draftContent !== undefined && patch.preview === undefined;
  return files.map((file) =>
    file.path === path
      ? {
          ...file,
          ...patch,
          previewTab:
            file.previewTab && draftMutation ? false : (patch.previewTab ?? file.previewTab)
        }
      : file
  );
}

export function revealLineInOpenFile(
  files: readonly OpenEditorFile[],
  path: string,
  line: number | null
): OpenEditorFile[] {
  return files.map((file) =>
    file.path === path
      ? { ...file, targetLine: line, targetLineRequestId: file.targetLineRequestId + 1 }
      : file
  );
}

export function closeOpenFile(
  files: readonly OpenEditorFile[],
  path: string
): OpenEditorFile[] {
  return files.filter((file) => file.path !== path);
}

export function modelPathToDisposeOnClose(
  file: Pick<OpenEditorFile, 'path' | 'dirty'> | null
): string | null {
  return file && !file.dirty ? file.path : null;
}

export function activePathAfterClose(
  files: readonly OpenEditorFile[],
  closedPath: string,
  activePath: string | null
): string | null {
  if (activePath !== closedPath) {
    return activePath !== null && isFileOpen(files, activePath) ? activePath : null;
  }
  const closedIndex = files.findIndex((file) => file.path === closedPath);
  if (closedIndex < 0) return activePath;
  const remaining = closeOpenFile(files, closedPath);
  return remaining[closedIndex]?.path ?? remaining[closedIndex - 1]?.path ?? null;
}

export function needsRead(file: OpenEditorFile): boolean {
  return file.preview === null && !file.loading && file.error === null;
}

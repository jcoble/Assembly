/**
 * Pure open-file strip rules for `codeEditorStore.svelte.ts`.
 * Keyed by `(targetKey, path)` so identically named files across different
 * projects/worktrees/machines never collide and closed tabs are fully disposed.
 */

import type { FileOwnershipDto } from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
import type { SourceLanguage, SourcePreview, SourceRecord } from './codeEditorTypes';

export interface OpenEditorFile {
  /** Target-scoped identity key (`${targetKey}\0${path}` when targetKey is set, else `path`). */
  key: string;
  /** Canonical target key (`workbenchTargetKey(target)`), or `null` when untargeted. */
  targetKey: string | null;
  /** Owning secondary tab ID when opened in `workbenchNavigationStore`, else `null`. */
  tabId: string | null;
  /** Display / full path when root is known, else relative path. */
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
  /** Outside-session inspection read-only reason persisted across editor remounts. */
  readOnlyReason: string | null;
  /** True once the user explicitly clicks "Edit anyway" for this open buffer. */
  readOnlyUnlocked: boolean;
  targetLine: number | null;
  targetLineRequestId: number;
}

export interface OpenEditorFilePatch {
  tabId?: string | null;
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
  readOnlyReason?: string | null;
  readOnlyUnlocked?: boolean;
  targetLine?: number | null;
  previewTab?: boolean;
}

export interface OpenEditorFileOptions {
  preview?: boolean;
  pin?: boolean;
  target?: WorkbenchTarget | null;
  targetKey?: string | null;
  tabId?: string | null;
  readOnlyReason?: string | null;
}

export function editorFileKey(targetKey: string | null | undefined, path: string): string {
  const normalizedTarget = targetKey?.trim() || '';
  return normalizedTarget ? `${normalizedTarget}\0${path}` : path;
}

export function openEditorFileFromRecord(
  record: SourceRecord,
  target: WorkbenchTarget | null = null,
  targetKey: string | null = null,
  tabId: string | null = null
): OpenEditorFile {
  const resolvedTargetKey = targetKey?.trim() || null;
  return {
    key: editorFileKey(resolvedTargetKey, record.path),
    targetKey: resolvedTargetKey,
    tabId: tabId?.trim() || null,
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
    readOnlyReason: null,
    readOnlyUnlocked: false,
    targetLine: null,
    targetLineRequestId: 0
  };
}

/**
 * Finds an open editor file by its exact identity `key`, scoped to `targetKey` when provided,
 * or by its owning `tabId`. Never falls back to matching bare `relativePath` across targets.
 */
export function findOpenFile(
  files: readonly OpenEditorFile[],
  keyOrPath: string,
  targetKey?: string | null,
  tabId?: string | null
): OpenEditorFile | null {
  const exactKey = files.find((file) => file.key === keyOrPath);
  if (exactKey) return exactKey;

  const normalizedTarget = targetKey?.trim() || null;
  const normalizedTabId = tabId?.trim() || null;

  if (normalizedTarget !== null) {
    const byTarget = files.find(
      (file) =>
        file.targetKey === normalizedTarget &&
        (file.path === keyOrPath || file.relativePath === keyOrPath)
    );
    if (byTarget) return byTarget;
    if (normalizedTabId !== null) {
      return files.find((file) => file.tabId === normalizedTabId) ?? null;
    }
    return null;
  }

  if (normalizedTabId !== null) {
    return files.find((file) => file.tabId === normalizedTabId) ?? null;
  }

  const byFullPath = files.find((file) => file.path === keyOrPath);
  if (byFullPath) return byFullPath;

  return files.find((file) => file.targetKey === null && file.relativePath === keyOrPath) ?? null;
}

export function isFileOpen(
  files: readonly OpenEditorFile[],
  keyOrPath: string,
  targetKey?: string | null,
  tabId?: string | null
): boolean {
  return findOpenFile(files, keyOrPath, targetKey, tabId) !== null;
}

export function upsertOpenFile(
  files: readonly OpenEditorFile[],
  record: SourceRecord,
  options: OpenEditorFileOptions = {}
): OpenEditorFile[] {
  const targetKey = options.targetKey?.trim() || null;
  const tabId = options.tabId?.trim() || null;
  const key = editorFileKey(targetKey, record.path);
  const existing = findOpenFile(files, key, targetKey);
  if (existing) {
    const patch: OpenEditorFilePatch = {};
    if (options.pin || !options.preview) patch.previewTab = false;
    if (options.target !== undefined) patch.target = options.target;
    if (tabId && existing.tabId !== tabId) patch.tabId = tabId;
    if (
      options.readOnlyReason &&
      !existing.readOnlyUnlocked &&
      !existing.readOnlyReason &&
      !existing.dirty
    ) {
      patch.readOnlyReason = options.readOnlyReason;
    }
    return Object.keys(patch).length > 0 ? patchOpenFile(files, existing.key, patch) : [...files];
  }
  const entry = {
    ...openEditorFileFromRecord(record, options.target ?? null, targetKey, tabId),
    readOnlyReason: options.readOnlyReason ?? null,
    previewTab: Boolean(options.preview && !options.pin)
  };
  if (!entry.previewTab) return [...files, entry];
  const previewIndex = files.findIndex((file) => file.previewTab);
  if (previewIndex < 0) return [...files, entry];
  return files.map((file, index) => (index === previewIndex ? entry : file));
}

export function patchOpenFile(
  files: readonly OpenEditorFile[],
  keyOrPath: string,
  patch: OpenEditorFilePatch
): OpenEditorFile[] {
  const target = findOpenFile(files, keyOrPath);
  if (!target) return [...files];
  const draftMutation = patch.draftContent !== undefined && patch.preview === undefined;
  return files.map((file) =>
    file.key === target.key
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
  keyOrPath: string,
  line: number | null
): OpenEditorFile[] {
  const target = findOpenFile(files, keyOrPath);
  if (!target) return [...files];
  return files.map((file) =>
    file.key === target.key
      ? { ...file, targetLine: line, targetLineRequestId: file.targetLineRequestId + 1 }
      : file
  );
}

export function closeOpenFile(
  files: readonly OpenEditorFile[],
  keyOrPath: string,
  targetKey?: string | null,
  tabId?: string | null
): OpenEditorFile[] {
  const target = findOpenFile(files, keyOrPath, targetKey, tabId);
  if (!target) return [...files];
  return files.filter((file) => file.key !== target.key);
}

export function modelPathToDisposeOnClose(
  file: Pick<OpenEditorFile, 'path' | 'dirty'> | null
): string | null {
  return file && !file.dirty ? file.path : null;
}

export function activeKeyAfterClose(
  files: readonly OpenEditorFile[],
  closedKey: string,
  activeKey: string | null
): string | null {
  if (activeKey !== closedKey) {
    return activeKey !== null && isFileOpen(files, activeKey) ? activeKey : null;
  }
  const closedIndex = files.findIndex((file) => file.key === closedKey);
  if (closedIndex < 0) return activeKey;
  const remaining = closeOpenFile(files, closedKey);
  return remaining[closedIndex]?.key ?? remaining[closedIndex - 1]?.key ?? null;
}

/**
 * Marks a read-only open file as explicitly unlocked ("Edit anyway") so subsequent
 * editor remounts keep it editable until the tab is closed.
 */
export function unlockOpenFile(
  files: readonly OpenEditorFile[],
  keyOrPath: string
): OpenEditorFile[] {
  return patchOpenFile(files, keyOrPath, {
    readOnlyReason: null,
    readOnlyUnlocked: true
  });
}

/**
 * Clears transient in-flight IO flags (`loading`, `saving`) on retained open files
 * when an `EditorPanel` unmounts and cancels its local requests, so remounting the
 * editor can restart reads (`needsRead === true`) and saves cleanly.
 */
export function clearPendingOpenFileOperations(
  files: readonly OpenEditorFile[]
): OpenEditorFile[] {
  let changed = false;
  const next = files.map((file) => {
    if (!file.loading && !file.saving) return file;
    changed = true;
    return { ...file, loading: false, saving: false };
  });
  return changed ? next : (files as OpenEditorFile[]);
}

export function needsRead(file: OpenEditorFile): boolean {
  return file.preview === null && !file.loading && file.error === null;
}

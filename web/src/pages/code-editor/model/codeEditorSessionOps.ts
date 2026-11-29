/**
 * Imperative read / save / conflict-resolution coordinator for `EditorPanel.svelte`.
 * Split out to keep `EditorPanel.svelte` focused and well under the 600-line file cap.
 */

import { BackendGapError } from '@/shared/api';
import { workbenchSignalsStore, type WorkbenchTarget } from '@/shared/routing';
import {
  readSourceLspStatus,
  setWorkspaceLanguageIntelligence,
  warmSourceLspForRoot
} from '../api/codeEditorLspSocket';
import { readEditorBinaryImage } from '../api/codeEditorSocket';
import { createCodeEditorFileIo, type CodeEditorFileIo } from './codeEditorFileIo';
import { rasterImageMimeType } from './codeEditorMarkdownPreview';
import {
  activeCodeEditorFile,
  clearCodeEditorFileConflict,
  codeEditorFileFor,
  discardCodeEditorFileDraft,
  markCodeEditorFileLoading,
  setCodeEditorFileConflict,
  setCodeEditorFileError,
  setCodeEditorFilePreview,
  setCodeEditorFileSaving
} from './codeEditorStore.svelte';
import type { SourceRecord } from './codeEditorTypes';

export interface EditorSessionIoOptions {
  isDestroyed(): boolean;
  isBusy(): boolean;
  isRootAvailable(): boolean;
  isReadOnly(path: string): boolean;
  getDefaultTarget(): WorkbenchTarget | null;
  getActiveProjectRoot(): string;
  isFullMode(): boolean;
  setBinaryImageNote(note: string | null): void;
  onSyncIntelligence(): void;
}

export interface EditorSessionIo {
  readonly fileIo: CodeEditorFileIo;
  readFile(
    record: SourceRecord,
    fileTarget: WorkbenchTarget | null,
    externalChange?: boolean
  ): Promise<void>;
  saveFile(path: string, expectedRevisionOverride?: string): Promise<boolean>;
  reloadConflictedFile(): Promise<void>;
  overwriteConflictedFile(): Promise<void>;
}

export function createEditorSessionIo(options: EditorSessionIoOptions): EditorSessionIo {
  const fileIo = createCodeEditorFileIo();

  async function warmLspQuietly(root: string, language: string): Promise<void> {
    try {
      await setWorkspaceLanguageIntelligence(root, true, language);
      await warmSourceLspForRoot(root);
      await readSourceLspStatus(root, language);
    } catch (error) {
      if (error instanceof BackendGapError) return;
    }
  }

  async function readFile(
    record: SourceRecord,
    fileTarget: WorkbenchTarget | null,
    externalChange = false
  ): Promise<void> {
    if (options.isDestroyed() || options.isBusy() || !options.isRootAvailable() || !fileTarget) {
      return;
    }
    const readOnly = options.isReadOnly(record.path);
    markCodeEditorFileLoading(record.path);

    if (rasterImageMimeType(record.fileName)) {
      try {
        await readEditorBinaryImage(record.path);
      } catch (error) {
        if (!options.isDestroyed() && codeEditorFileFor(record.path)) {
          options.setBinaryImageNote(
            error instanceof BackendGapError
              ? 'Binary image preview is not yet available over the .NET file socket.'
              : error instanceof Error
                ? error.message
                : String(error)
          );
          setCodeEditorFilePreview(
            record.path,
            { ...record, content: '', lineCount: 0, revision: '' },
            null,
            true
          );
        }
      }
      return;
    }

    options.setBinaryImageNote(null);
    const outcome = await fileIo.readFile({
      key: record.path,
      target: fileTarget,
      relativePath: record.relativePath
    });
    if (options.isDestroyed() || outcome.status === 'aborted' || !codeEditorFileFor(record.path)) {
      return;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileError(
        record.path,
        externalChange
          ? `File changed outside Assembly and could not be refreshed: ${outcome.message}`
          : `Could not read this file: ${outcome.message}`
      );
      return;
    }
    const { result } = outcome;
    if (result.binary) {
      setCodeEditorFileError(record.path, 'Binary file cannot be edited as UTF-8 text.');
      return;
    }
    setCodeEditorFilePreview(
      record.path,
      {
        ...record,
        byteCount: result.size,
        content: result.content,
        lineCount: result.lineCount,
        revision: result.revision
      },
      null,
      readOnly,
      result.owner
    );
    options.onSyncIntelligence();
    const root = options.getActiveProjectRoot();
    if (!readOnly && options.isFullMode() && root) {
      void warmLspQuietly(root, record.language);
    }
  }

  async function saveFile(path: string, expectedRevisionOverride?: string): Promise<boolean> {
    if (options.isDestroyed() || !options.isRootAvailable()) return false;
    const file = codeEditorFileFor(path);
    if (!file?.dirty) return true;
    const fileTarget = file.target ?? options.getDefaultTarget();
    if (
      file.saving ||
      options.isReadOnly(path) ||
      file.draftContent === null ||
      (file.conflict && !expectedRevisionOverride) ||
      !file.preview ||
      !fileTarget
    ) {
      return false;
    }
    const content = file.draftContent;
    const expectedRevision = expectedRevisionOverride ?? file.baseRevision ?? file.preview.revision;
    setCodeEditorFileSaving(file.path, true);
    const outcome = await fileIo.saveFile({
      key: file.path,
      target: fileTarget,
      relativePath: file.relativePath,
      content,
      expectedRevision,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || !codeEditorFileFor(file.path)) return false;
    if (outcome.status === 'aborted') {
      setCodeEditorFileSaving(file.path, false);
      return false;
    }
    if (outcome.status === 'conflict') {
      setCodeEditorFileConflict(file.path, outcome.message);
      return false;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileSaving(file.path, false);
      setCodeEditorFileError(file.path, `Could not save this file: ${outcome.message}`);
      return false;
    }
    const lineCount = content.length === 0 ? 0 : content.split(/\r\n|\r|\n/).length;
    const byteCount = new TextEncoder().encode(content).length;
    setCodeEditorFilePreview(
      file.path,
      { ...file.preview, content, byteCount, lineCount, revision: outcome.revision },
      content,
      false,
      file.owner
    );
    workbenchSignalsStore.bumpFileTree();
    workbenchSignalsStore.bumpGitWorkingCopy();
    return true;
  }

  async function reloadConflictedFile(): Promise<void> {
    const file = activeCodeEditorFile();
    const fileTarget = file?.target ?? options.getDefaultTarget();
    if (!file?.preview || !fileTarget) return;
    markCodeEditorFileLoading(file.path);
    const outcome = await fileIo.readFile({
      key: file.path,
      target: fileTarget,
      relativePath: file.relativePath,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || outcome.status === 'aborted' || !codeEditorFileFor(file.path)) {
      return;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileError(file.path, `Could not reload this file: ${outcome.message}`);
      return;
    }
    setCodeEditorFilePreview(
      file.path,
      {
        ...file.preview,
        byteCount: outcome.result.size,
        content: outcome.result.content,
        lineCount: outcome.result.lineCount,
        revision: outcome.result.revision
      },
      null,
      false,
      outcome.result.owner
    );
    discardCodeEditorFileDraft(file.path);
  }

  async function overwriteConflictedFile(): Promise<void> {
    const file = activeCodeEditorFile();
    const fileTarget = file?.target ?? options.getDefaultTarget();
    if (!file?.preview || !file.dirty || !file.conflict || !fileTarget) return;
    const latest = await fileIo.readFile({
      key: `${file.path}:overwrite-check`,
      target: fileTarget,
      relativePath: file.relativePath,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || latest.status !== 'loaded') return;
    clearCodeEditorFileConflict(file.path);
    await saveFile(file.path, latest.result.revision);
  }

  return { fileIo, readFile, saveFile, reloadConflictedFile, overwriteConflictedFile };
}

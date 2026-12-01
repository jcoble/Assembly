/**
 * Imperative read / save / conflict-resolution coordinator for `EditorPanel.svelte`.
 * Split out to keep `EditorPanel.svelte` focused and well under the 600-line file cap.
 */

import { isSocketAbort } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { workbenchSignalsStore, type WorkbenchTarget } from '@/shared/routing';
import {
  connectNativeCsharpLanguageServer,
  readSourceLspStatus,
  setWorkspaceLanguageIntelligence,
  warmSourceLspForRoot
} from '../api/codeEditorLspSocket';
import { base64ToBlobUrl, readEditorBinaryImage } from '../api/codeEditorSocket';
import { createCodeEditorFileIo, type CodeEditorFileIo } from './codeEditorFileIo';
import { normalizeLspRoot, resolveLspMachine } from './codeEditorLspPath';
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

export interface EditorImagePreview {
  key: string;
  url: string;
  mimeType: string;
  size: number;
}

export interface EditorSessionIoOptions {
  isDestroyed(): boolean;
  isBusy(): boolean;
  isRootAvailable(): boolean;
  isReadOnly(path: string): boolean;
  getDefaultTarget(): WorkbenchTarget | null;
  getActiveProjectRoot(): string;
  isFullMode(): boolean;
  setImagePreview(fileKey: string, preview: EditorImagePreview | null): void;
  setBinaryImageNote(note: string | null): void;
  onSyncIntelligence(): void;
  onRefreshDiagnostics?(): void;
  onLspStatus?(status: unknown): void;
}

export interface EditorSessionIo {
  readonly fileIo: CodeEditorFileIo;
  cancelBinaryRead(): void;
  readFile(
    fileKey: string,
    record: SourceRecord,
    fileTarget: WorkbenchTarget | null,
    externalChange?: boolean
  ): Promise<void>;
  saveFile(fileKey: string, expectedRevisionOverride?: string): Promise<boolean>;
  reloadConflictedFile(): Promise<void>;
  overwriteConflictedFile(): Promise<void>;
}

export function createEditorSessionIo(options: EditorSessionIoOptions): EditorSessionIo {
  const fileIo = createCodeEditorFileIo();
  const binaryReadScope = createAbortScope();

  async function warmLspQuietly(root: string, language: string, fileTarget: WorkbenchTarget): Promise<void> {
    const lspRoot = normalizeLspRoot(root);
    if (!lspRoot) return;
    const machine = resolveLspMachine(fileTarget.machine, root);
    try {
      await setWorkspaceLanguageIntelligence(lspRoot, true, language, { machine });
      if (language.toLowerCase() === 'csharp' || language.toLowerCase() === 'c#') {
        await connectNativeCsharpLanguageServer(lspRoot, { machine });
      }
      await warmSourceLspForRoot(lspRoot, { machine, language });
      const status = await readSourceLspStatus(lspRoot, language, { machine });
      if (!options.isDestroyed()) options.onLspStatus?.(status);
    } catch {
      // Non-fatal: editing works without a warm server.
    }
  }

  async function readFile(
    fileKey: string,
    record: SourceRecord,
    fileTarget: WorkbenchTarget | null,
    externalChange = false
  ): Promise<void> {
    if (options.isDestroyed() || options.isBusy() || !options.isRootAvailable() || !fileTarget) {
      return;
    }
    const readOnly = options.isReadOnly(fileKey);
    markCodeEditorFileLoading(fileKey);

    const expectedMime = rasterImageMimeType(record.fileName);
    if (expectedMime) {
      const signal = binaryReadScope.next();
      options.setBinaryImageNote(null);
      try {
        const result = await readEditorBinaryImage({
          target: fileTarget,
          relativePath: record.relativePath,
          signal
        });
        if (signal.aborted || options.isDestroyed() || !codeEditorFileFor(fileKey)) return;
        const mimeType = result.mimeType || expectedMime;
        const url = base64ToBlobUrl(result.base64, mimeType);
        options.setImagePreview(fileKey, { key: fileKey, url, mimeType, size: result.size });
        setCodeEditorFilePreview(
          fileKey,
          { ...record, byteCount: result.size, content: '', lineCount: 0, revision: result.revision, binary: true },
          null,
          true,
          result.owner
        );
      } catch (error) {
        if (signal.aborted || isSocketAbort(error)) return;
        if (!options.isDestroyed() && codeEditorFileFor(fileKey)) {
          options.setImagePreview(fileKey, null);
          options.setBinaryImageNote(error instanceof Error ? error.message : String(error));
          setCodeEditorFileError(
            fileKey,
            `Could not read this image: ${error instanceof Error ? error.message : String(error)}`
          );
        }
      }
      return;
    }

    binaryReadScope.dispose();
    options.setBinaryImageNote(null);
    const outcome = await fileIo.readFile({
      key: fileKey,
      target: fileTarget,
      relativePath: record.relativePath
    });
    if (options.isDestroyed() || outcome.status === 'aborted' || !codeEditorFileFor(fileKey)) {
      return;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileError(
        fileKey,
        externalChange
          ? `File changed outside Assembly and could not be refreshed: ${outcome.message}`
          : `Could not read this file: ${outcome.message}`
      );
      return;
    }
    const { result } = outcome;
    if (result.binary) {
      setCodeEditorFileError(fileKey, 'Binary file cannot be edited as UTF-8 text.');
      return;
    }
    setCodeEditorFilePreview(
      fileKey,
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
      void warmLspQuietly(root, record.language, fileTarget);
      options.onRefreshDiagnostics?.();
    }
  }

  async function saveFile(fileKey: string, expectedRevisionOverride?: string): Promise<boolean> {
    if (options.isDestroyed() || !options.isRootAvailable()) return false;
    const file = codeEditorFileFor(fileKey);
    if (!file?.dirty) return true;
    const fileTarget = file.target ?? options.getDefaultTarget();
    if (
      file.saving ||
      options.isReadOnly(file.key) ||
      file.draftContent === null ||
      (file.conflict && !expectedRevisionOverride) ||
      !file.preview ||
      !fileTarget
    ) {
      return false;
    }
    const content = file.draftContent;
    const expectedRevision = expectedRevisionOverride ?? file.baseRevision ?? file.preview.revision;
    setCodeEditorFileSaving(file.key, true);
    const outcome = await fileIo.saveFile({
      key: file.key,
      target: fileTarget,
      relativePath: file.relativePath,
      content,
      expectedRevision,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || !codeEditorFileFor(file.key)) return false;
    if (outcome.status === 'aborted') {
      setCodeEditorFileSaving(file.key, false);
      return false;
    }
    if (outcome.status === 'conflict') {
      setCodeEditorFileConflict(file.key, outcome.message);
      return false;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileSaving(file.key, false);
      setCodeEditorFileError(file.key, `Could not save this file: ${outcome.message}`);
      return false;
    }
    const lineCount = content.length === 0 ? 0 : content.split(/\r\n|\r|\n/).length;
    const byteCount = new TextEncoder().encode(content).length;
    setCodeEditorFilePreview(
      file.key,
      { ...file.preview, content, byteCount, lineCount, revision: outcome.revision },
      content,
      false,
      file.owner
    );
    workbenchSignalsStore.bumpFileTree();
    workbenchSignalsStore.bumpGitWorkingCopy();
    options.onSyncIntelligence();
    if (!options.isReadOnly(file.key) && options.isFullMode()) options.onRefreshDiagnostics?.();
    return true;
  }

  async function reloadConflictedFile(): Promise<void> {
    const file = activeCodeEditorFile();
    const fileTarget = file?.target ?? options.getDefaultTarget();
    if (!file?.preview || !fileTarget) return;
    markCodeEditorFileLoading(file.key);
    const outcome = await fileIo.readFile({
      key: file.key,
      target: fileTarget,
      relativePath: file.relativePath,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || outcome.status === 'aborted' || !codeEditorFileFor(file.key)) {
      return;
    }
    if (outcome.status === 'error') {
      setCodeEditorFileError(file.key, `Could not reload this file: ${outcome.message}`);
      return;
    }
    setCodeEditorFilePreview(
      file.key,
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
    discardCodeEditorFileDraft(file.key);
    options.onSyncIntelligence();
    if (!options.isReadOnly(file.key) && options.isFullMode()) options.onRefreshDiagnostics?.();
  }

  async function overwriteConflictedFile(): Promise<void> {
    const file = activeCodeEditorFile();
    const fileTarget = file?.target ?? options.getDefaultTarget();
    if (!file?.preview || !file.dirty || !file.conflict || !fileTarget) return;
    const latest = await fileIo.readFile({
      key: `${file.key}:overwrite-check`,
      target: fileTarget,
      relativePath: file.relativePath,
      expectedOwner: file.owner
    });
    if (options.isDestroyed() || latest.status !== 'loaded') return;
    clearCodeEditorFileConflict(file.key);
    await saveFile(file.key, latest.result.revision);
  }

  return {
    fileIo,
    cancelBinaryRead: () => binaryReadScope.dispose(),
    readFile,
    saveFile,
    reloadConflictedFile,
    overwriteConflictedFile
  };
}

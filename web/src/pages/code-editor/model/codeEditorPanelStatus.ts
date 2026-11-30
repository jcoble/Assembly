/**
 * Pure language-intelligence status/title derivation helpers for `EditorPanel.svelte`.
 */

import type { IntelligenceSettings } from '@/shared/config';

export function languageServerEnabledForLanguage(
  language: string | null | undefined,
  enabled: IntelligenceSettings['languageServerEnabled']
): boolean | null {
  const normalized = language?.toLowerCase();
  if (normalized === 'csharp' || normalized === 'c#') return enabled.csharp;
  if (
    normalized === 'typescript' ||
    normalized === 'javascript' ||
    normalized === 'tsx' ||
    normalized === 'jsx'
  ) {
    return enabled.typescript;
  }
  if (normalized === 'rust') return enabled.rust;
  return null;
}

export function describeLanguageIntelligenceTitle(args: {
  projectRoot: string;
  language: string | null | undefined;
  languageServersEnabled: boolean;
  activeServerEnabled: boolean | null;
  fullMode: boolean;
}): string {
  if (!args.projectRoot) return 'Open a file in a project to switch this on.';
  if (!args.languageServersEnabled) return 'Editor-only — Supercharged is switched off in Settings.';
  if (args.activeServerEnabled === false) {
    return 'Editor-only — this language server is switched off in Settings.';
  }
  if (args.language && args.activeServerEnabled === null) {
    return `Editor-only — no language server for ${args.language}.`;
  }
  return args.fullMode
    ? 'Language intelligence is on for this project. Syntax highlighting is active while .NET language servers connect.'
    : 'Read mode: files open with colouring only, and no language server is started.';
}

import { lookupSourceLspCodeActions } from '../api/codeEditorLspSocket';
import { sourceRecordFromPath, upgradeUnknownLanguage } from './codeEditorLanguage';
import { normalizeLspPath, normalizeLspRoot, resolveLspMachine } from './codeEditorLspPath';
import { activeCodeEditorFile, codeEditorFileFor, codeEditorState, setCodeEditorFileDraft } from './codeEditorStore.svelte';
import { workbenchTargetSessionField } from '@/shared/routing';
import type { OpenEditorFile } from './codeEditorStoreOps';
import {
  applySourceTextEdits,
  type SourceCodeAction,
  type SourceCodeActionLookupRequest,
  type SourcePreview,
  type SourceRecord
} from './codeEditorTypes';

export function recordForEditorPath(path: string, projectRoot: string): SourceRecord {
  const record = sourceRecordFromPath(projectRoot || null, path);
  const language = upgradeUnknownLanguage(record.path, record.language);
  return language === record.language ? record : { ...record, language };
}

export function previewOrPlaceholderForFile(file: OpenEditorFile | null): SourcePreview | null {
  if (!file) return null;
  if (file.preview) return file.preview;
  return {
    path: file.path,
    relativePath: file.relativePath,
    fileName: file.fileName,
    language: file.language,
    byteCount: 0,
    content: '',
    lineCount: 1,
    revision: ''
  };
}

export async function saveAllDirtyEditorFiles(
  saveOne: (fileKey: string) => Promise<boolean>
): Promise<boolean> {
  for (const file of codeEditorState.openFiles.filter((item) => item.dirty)) {
    if (!(await saveOne(file.key))) return false;
  }
  return true;
}

export async function lookupEditorCodeActions(
  fullMode: boolean,
  readOnly: boolean,
  request: SourceCodeActionLookupRequest
): Promise<SourceCodeAction[]> {
  if (!fullMode || readOnly) return [];
  const file = activeCodeEditorFile();
  const rawRoot = codeEditorState.projectRoot;
  const root = normalizeLspRoot(rawRoot);
  if (!file?.preview || !root) return [];
  const machine = resolveLspMachine(file.target?.machine, rawRoot);
  const session = file.target ? workbenchTargetSessionField(file.target) : undefined;
  try {
    return await lookupSourceLspCodeActions(
      {
        root,
        preview: {
          ...file.preview,
          path: normalizeLspPath(file.preview.path),
          content: file.draftContent ?? file.preview.content
        },
        startLine: request.startLine,
        startColumn: request.startColumn,
        endLine: request.endLine,
        endColumn: request.endColumn,
        diagnostics: request.diagnostics,
        limit: 50
      },
      { ...(machine ? { machine } : {}), ...(session ? { session } : {}) }
    );
  } catch {
    return [];
  }
}

export async function applyEditorWorkspaceEdits(
  fullMode: boolean,
  action: SourceCodeAction
): Promise<void> {
  const activePath = codeEditorState.activePath;
  if (!activePath || !fullMode) return;
  for (const fileEdit of action.files) {
    if (fileEdit.path === activePath || fileEdit.edits.length === 0) continue;
    const file = codeEditorFileFor(fileEdit.path);
    if (file?.preview) {
      setCodeEditorFileDraft(
        file.key,
        applySourceTextEdits(file.draftContent ?? file.preview.content, fileEdit.edits)
      );
    }
  }
}


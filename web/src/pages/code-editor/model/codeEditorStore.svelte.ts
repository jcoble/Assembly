/**
 * Svelte 5 runes state for the Code Editor (`pages/code-editor/`).
 * Holds target-scoped open file buffers and disposal hooks so closing any tab
 * (clean, dirty-discarded, last, or background) disposes state immediately even
 * when `CodeEditorPage` is unmounted.
 */

import { workbenchTargetKey, type WorkbenchTarget } from '@/shared/routing';
import { sourceRecordFromPath } from './codeEditorLanguage';
import {
  createCodeEditorStoreController,
  createInitialCodeEditorStoreState,
  type CloseTabRequest,
  type CodeEditorStoreState
} from './codeEditorStoreController';

export type { CloseTabRequest } from './codeEditorStoreController';
export type { OpenEditorFile } from './codeEditorStoreOps';

export const codeEditorState = $state<CodeEditorStoreState>(createInitialCodeEditorStoreState());

const controller = createCodeEditorStoreController({
  state: codeEditorState,
  targetKeyOf: (target?: WorkbenchTarget | null) => (target ? workbenchTargetKey(target) : null),
  recordFromPath: sourceRecordFromPath
});

export const {
  registerCodeEditorDisposeHook,
  activateCodeEditor,
  setCodeEditorProjectRoot,
  activeCodeEditorFile,
  codeEditorFileFor,
  isCodeEditorPathDirty,
  requestCloseCodeEditorTab,
  clearCodeEditorCloseTabRequest,
  openCodeEditorFile,
  pinCodeEditorFile,
  setActiveCodeEditorFile,
  closeCodeEditorFile,
  disposeCodeEditorTab,
  markCodeEditorFileLoading,
  setCodeEditorFilePreview,
  clearCodeEditorFileLoading,
  clearPendingCodeEditorOperations,
  unlockCodeEditorFile,
  setCodeEditorFileDraft,
  setCodeEditorFileSaving,
  setCodeEditorFileConflict,
  discardCodeEditorFileDraft,
  clearCodeEditorFileConflict,
  setCodeEditorFileError,
  revealCodeEditorLine,
  setCodeEditorSymbols,
  restoreCodeEditorFiles,
  resetCodeEditorState
} = controller;

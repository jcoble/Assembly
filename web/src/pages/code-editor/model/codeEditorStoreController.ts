/**
 * Imperative mutation controller for `codeEditorStore.svelte.ts`.
 * Kept free of Svelte rune syntax and `@/` runtime aliases so Svelte 5 reactivity
 * teardown edge cases can be tested directly under `node --test`.
 */

import type { FileOwnershipDto } from '@/shared/api';
import type { WorkbenchTarget } from '@/shared/routing';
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
} from './codeEditorStoreOps.ts';
import type { SourcePreview, SourceRecord, SourceSymbol } from './codeEditorTypes.ts';

export interface CloseTabRequest {
  seq: number;
  tabId: string;
  path: string;
  target?: WorkbenchTarget | null;
}

export interface CodeEditorStoreState {
  activated: boolean;
  projectRoot: string | null;
  openFiles: OpenEditorFile[];
  activeKey: string | null;
  activePath: string | null;
  symbols: SourceSymbol[];
  closeTabRequest: CloseTabRequest | null;
}

export interface CodeEditorStoreDeps {
  state: CodeEditorStoreState;
  targetKeyOf(target?: WorkbenchTarget | null): string | null;
  recordFromPath(projectRoot: string | null, path: string): SourceRecord;
}

export function createInitialCodeEditorStoreState(): CodeEditorStoreState {
  return {
    activated: false,
    projectRoot: null,
    openFiles: [],
    activeKey: null,
    activePath: null,
    symbols: [],
    closeTabRequest: null
  };
}

export function createCodeEditorStoreController({
  state,
  targetKeyOf,
  recordFromPath
}: CodeEditorStoreDeps) {
  let closeTabRequestSeq = 0;
  const disposeHooks = new Set<(file: OpenEditorFile) => void>();

  // Non-reactive mirrors of `state.openFiles` / `state.activeKey` / `state.projectRoot`.
  // During Svelte 5 effect teardown (`is_destroying_effect`), reads of `$state` signals
  // mutated in the same reactive flush return their pre-flush `old_values`. Reading from
  // these immediate mirrors prevents teardown cleanup (`clearPendingCodeEditorOperations`)
  // from overwriting `state.openFiles` with stale pre-close files and resurrecting a
  // discarded sole tab.
  let currentOpenFiles: OpenEditorFile[] = [...state.openFiles];
  let currentActiveKey: string | null = state.activeKey;
  let currentProjectRoot: string | null = state.projectRoot;

  function setOpenFiles(next: OpenEditorFile[]): void {
    currentOpenFiles = next;
    state.openFiles = next;
  }

  function syncActiveFile(nextKey: string | null): void {
    const next = nextKey ? findOpenFile(currentOpenFiles, nextKey) : null;
    currentActiveKey = next?.key ?? null;
    state.activeKey = currentActiveKey;
    state.activePath = next?.path ?? null;
  }

  function setCodeEditorProjectRoot(projectRoot: string | null): void {
    currentProjectRoot = projectRoot && projectRoot.trim().length > 0 ? projectRoot : null;
    state.projectRoot = currentProjectRoot;
  }

  function closeCodeEditorFile(
    keyOrPath: string,
    target?: WorkbenchTarget | null,
    tabId?: string | null
  ): OpenEditorFile | null {
    const existing = findOpenFile(currentOpenFiles, keyOrPath, targetKeyOf(target), tabId);
    if (!existing) return null;
    const previousActiveKey = currentActiveKey;
    const nextActiveKey = activeKeyAfterClose(currentOpenFiles, existing.key, previousActiveKey);
    setOpenFiles(closeOpenFile(currentOpenFiles, existing.key));
    syncActiveFile(nextActiveKey);
    if (nextActiveKey !== previousActiveKey) state.symbols = [];
    return existing;
  }

  return {
    registerCodeEditorDisposeHook(hook: (file: OpenEditorFile) => void): () => void {
      disposeHooks.add(hook);
      return () => {
        disposeHooks.delete(hook);
      };
    },

    activateCodeEditor(projectRoot?: string | null): void {
      state.activated = true;
      if (projectRoot !== undefined) setCodeEditorProjectRoot(projectRoot);
    },

    setCodeEditorProjectRoot,

    activeCodeEditorFile(): OpenEditorFile | null {
      return state.activeKey ? findOpenFile(state.openFiles, state.activeKey) : null;
    },

    codeEditorFileFor(
      keyOrPath: string,
      target?: WorkbenchTarget | null,
      tabId?: string | null
    ): OpenEditorFile | null {
      return findOpenFile(state.openFiles, keyOrPath, targetKeyOf(target), tabId);
    },

    isCodeEditorPathDirty(
      path?: string | null,
      target?: WorkbenchTarget | null,
      tabId?: string | null
    ): boolean {
      if (!path) return false;
      return Boolean(findOpenFile(state.openFiles, path, targetKeyOf(target), tabId)?.dirty);
    },

    requestCloseCodeEditorTab(
      tabId: string,
      path: string,
      target?: WorkbenchTarget | null
    ): void {
      closeTabRequestSeq += 1;
      state.closeTabRequest = { seq: closeTabRequestSeq, tabId, path, target };
    },

    clearCodeEditorCloseTabRequest(): void {
      state.closeTabRequest = null;
    },

    openCodeEditorFile(
      record: SourceRecord,
      options: OpenEditorFileOptions = {}
    ): OpenEditorFile {
      const targetKey = options.targetKey ?? targetKeyOf(options.target);
      setOpenFiles(
        upsertOpenFile(currentOpenFiles, record, {
          ...options,
          targetKey
        })
      );
      const key = editorFileKey(targetKey, record.path);
      const resolved = findOpenFile(currentOpenFiles, key, targetKey)!;
      syncActiveFile(resolved.key);
      return resolved;
    },

    pinCodeEditorFile(keyOrPath: string): void {
      setOpenFiles(patchOpenFile(currentOpenFiles, keyOrPath, { previewTab: false }));
    },

    setActiveCodeEditorFile(keyOrPath: string, target?: WorkbenchTarget | null): void {
      const existing = findOpenFile(currentOpenFiles, keyOrPath, targetKeyOf(target));
      if (existing) syncActiveFile(existing.key);
    },

    closeCodeEditorFile,

    disposeCodeEditorTab(
      path: string,
      target?: WorkbenchTarget | null,
      tabId?: string | null
    ): boolean {
      const closed = closeCodeEditorFile(path, target, tabId);
      if (!closed) return false;
      for (const hook of disposeHooks) hook(closed);
      return true;
    },

    markCodeEditorFileLoading(keyOrPath: string): void {
      setOpenFiles(
        patchOpenFile(currentOpenFiles, keyOrPath, {
          loading: true,
          error: null
        })
      );
    },

    setCodeEditorFilePreview(
      keyOrPath: string,
      preview: SourcePreview,
      committedContent: string | null = null,
      readOnly = false,
      owner?: FileOwnershipDto | null
    ): void {
      const file = findOpenFile(currentOpenFiles, keyOrPath);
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

      setOpenFiles(
        patchOpenFile(currentOpenFiles, file?.key ?? keyOrPath, {
          ...(owner !== undefined ? { owner } : {}),
          preview,
          draftContent: readOnly ? null : (retainedDraft ?? preview.content),
          dirty: !readOnly && retainedDraft !== null && retainedDraft !== preview.content,
          baseRevision: conflict ? (file?.baseRevision ?? null) : preview.revision,
          conflict,
          saving: false,
          loading: false,
          error: null
        })
      );
    },

    clearCodeEditorFileLoading(keyOrPath: string): void {
      setOpenFiles(patchOpenFile(currentOpenFiles, keyOrPath, { loading: false }));
    },

    clearPendingCodeEditorOperations(): void {
      const next = clearPendingOpenFileOperations(currentOpenFiles);
      if (next === currentOpenFiles) return;
      setOpenFiles(next);
    },

    unlockCodeEditorFile(keyOrPath: string): void {
      setOpenFiles(unlockOpenFile(currentOpenFiles, keyOrPath));
    },

    setCodeEditorFileDraft(keyOrPath: string, content: string): void {
      const file = findOpenFile(currentOpenFiles, keyOrPath);
      if (!file?.preview || file.draftContent === content) return;
      setOpenFiles(
        patchOpenFile(currentOpenFiles, file.key, {
          draftContent: content,
          dirty: content !== file.preview.content,
          conflict: content !== file.preview.content ? file.conflict : null
        })
      );
    },

    setCodeEditorFileSaving(keyOrPath: string, saving: boolean): void {
      setOpenFiles(patchOpenFile(currentOpenFiles, keyOrPath, { saving }));
    },

    setCodeEditorFileConflict(keyOrPath: string, message: string): void {
      setOpenFiles(
        patchOpenFile(currentOpenFiles, keyOrPath, {
          conflict: message,
          saving: false,
          error: null
        })
      );
    },

    discardCodeEditorFileDraft(keyOrPath: string): void {
      const file = findOpenFile(currentOpenFiles, keyOrPath);
      if (!file?.preview) return;
      setOpenFiles(
        patchOpenFile(currentOpenFiles, file.key, {
          draftContent: file.preview.content,
          dirty: false,
          conflict: null,
          error: null
        })
      );
    },

    clearCodeEditorFileConflict(keyOrPath: string): void {
      setOpenFiles(patchOpenFile(currentOpenFiles, keyOrPath, { conflict: null }));
    },

    setCodeEditorFileError(keyOrPath: string, message: string): void {
      setOpenFiles(
        patchOpenFile(currentOpenFiles, keyOrPath, {
          loading: false,
          error: message
        })
      );
    },

    revealCodeEditorLine(keyOrPath: string, line: number | null): void {
      const existing = findOpenFile(currentOpenFiles, keyOrPath);
      setOpenFiles(revealLineInOpenFile(currentOpenFiles, existing?.key ?? keyOrPath, line));
    },

    setCodeEditorSymbols(symbols: SourceSymbol[]): void {
      state.symbols = symbols;
    },

    restoreCodeEditorFiles(
      files: readonly { path: string; draftContent?: string; baseRevision?: string }[],
      activePath: string | null = null
    ): void {
      setOpenFiles(
        files.map((file) => ({
          ...openEditorFileFromRecord(recordFromPath(currentProjectRoot, file.path)),
          draftContent: file.draftContent ?? null,
          dirty: file.draftContent !== undefined,
          baseRevision: file.baseRevision ?? null,
          conflict: null
        }))
      );
      const matched = activePath ? findOpenFile(currentOpenFiles, activePath) : null;
      syncActiveFile(matched?.key ?? null);
      state.symbols = [];
    },

    resetCodeEditorState(): void {
      setOpenFiles([]);
      syncActiveFile(null);
      state.symbols = [];
    }
  };
}

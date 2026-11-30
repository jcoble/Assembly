/**
 * Pure cancellation-safe, conflict-aware file read & chunked save coordinator for `pages/code-editor/`.
 * Zero runtime alias imports so Kind 1 concurrency/cancellation tests run directly under `node --test`.
 */

import type { FileOwnershipDto, FileSaveResultDto } from '@/shared/api';
import type { AbortScope } from '@/shared/lib';
import type { WorkbenchTarget } from '@/shared/routing';

export interface CoordinatedFileReadResult {
  content: string;
  size: number;
  revision: string;
  lineCount: number;
  binary: boolean;
  owner: FileOwnershipDto;
}

export type CoordinatedReadOutcome =
  | { status: 'loaded'; result: CoordinatedFileReadResult }
  | { status: 'aborted' }
  | { status: 'error'; message: string };

export type CoordinatedSaveOutcome =
  | { status: 'saved'; revision: string }
  | { status: 'conflict'; message: string }
  | { status: 'aborted' }
  | { status: 'error'; message: string };

export interface CodeEditorFileIo {
  readFile(args: {
    key: string;
    target: WorkbenchTarget;
    relativePath: string;
    expectedOwner?: FileOwnershipDto | null;
  }): Promise<CoordinatedReadOutcome>;
  saveFile(args: {
    key: string;
    target: WorkbenchTarget;
    relativePath: string;
    content: string;
    expectedRevision: string;
    expectedOwner?: FileOwnershipDto | null;
    chunkBytes?: number;
  }): Promise<CoordinatedSaveOutcome>;
  cancelRead(key: string): void;
  cancelSave(key: string): void;
  cancelAll(): void;
  dispose(): void;
}

export interface CodeEditorFileIoDeps {
  createScope(): AbortScope;
  isAbort(error: unknown): boolean;
  readOverSocket(args: {
    target: WorkbenchTarget;
    relativePath: string;
    expectedOwner?: FileOwnershipDto | null;
    signal: AbortSignal;
  }): Promise<CoordinatedFileReadResult>;
  saveOverSocket(args: {
    target: WorkbenchTarget;
    relativePath: string;
    content: string;
    expectedRevision: string;
    expectedOwner?: FileOwnershipDto | null;
    chunkBytes?: number;
    signal: AbortSignal;
  }): Promise<FileSaveResultDto>;
}

export function createCodeEditorFileIoCoordinator(deps: CodeEditorFileIoDeps): CodeEditorFileIo {
  const readScopes = new Map<string, AbortScope>();
  const saveScopes = new Map<string, AbortScope>();
  let disposed = false;

  function scopeFor(map: Map<string, AbortScope>, key: string): AbortScope {
    let scope = map.get(key);
    if (!scope) {
      scope = deps.createScope();
      map.set(key, scope);
    }
    return scope;
  }

  return {
    async readFile(args): Promise<CoordinatedReadOutcome> {
      if (disposed) return { status: 'aborted' };
      const signal = scopeFor(readScopes, args.key).next();
      try {
        const result = await deps.readOverSocket({
          target: args.target,
          relativePath: args.relativePath,
          expectedOwner: args.expectedOwner,
          signal
        });
        if (signal.aborted || disposed) return { status: 'aborted' };
        return { status: 'loaded', result };
      } catch (error) {
        if (signal.aborted || disposed || deps.isAbort(error)) return { status: 'aborted' };
        return {
          status: 'error',
          message: error instanceof Error ? error.message : String(error)
        };
      }
    },

    async saveFile(args): Promise<CoordinatedSaveOutcome> {
      if (disposed) return { status: 'aborted' };
      const signal = scopeFor(saveScopes, args.key).next();
      try {
        const result = await deps.saveOverSocket({
          target: args.target,
          relativePath: args.relativePath,
          content: args.content,
          expectedRevision: args.expectedRevision,
          expectedOwner: args.expectedOwner,
          chunkBytes: args.chunkBytes,
          signal
        });
        if (signal.aborted || disposed) return { status: 'aborted' };
        if (result.state === 'saved' && result.revision) {
          return { status: 'saved', revision: result.revision };
        }
        if (result.state === 'conflict') {
          return {
            status: 'conflict',
            message:
              result.error?.message || 'File changed on disk while this draft has unsaved edits.'
          };
        }
        return {
          status: 'error',
          message: result.error?.message || 'The file could not be saved.'
        };
      } catch (error) {
        if (signal.aborted || disposed || deps.isAbort(error)) return { status: 'aborted' };
        return {
          status: 'error',
          message: error instanceof Error ? error.message : String(error)
        };
      }
    },

    cancelRead(key: string): void {
      readScopes.get(key)?.dispose();
      readScopes.delete(key);
    },

    cancelSave(key: string): void {
      saveScopes.get(key)?.dispose();
      saveScopes.delete(key);
    },

    cancelAll(): void {
      for (const scope of readScopes.values()) scope.dispose();
      for (const scope of saveScopes.values()) scope.dispose();
      readScopes.clear();
      saveScopes.clear();
    },

    dispose(): void {
      disposed = true;
      this.cancelAll();
    }
  };
}

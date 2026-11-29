export interface CommitFilesLoadEntry<TFile> {
  files: TFile[];
  loading: boolean;
  loaded: boolean;
  error: string;
}

export interface CommitFilesLoaderDeps<TFile> {
  createEntry: (sha: string) => CommitFilesLoadEntry<TFile>;
  getEntry: (sha: string) => CommitFilesLoadEntry<TFile> | undefined;
  setEntry: (sha: string, entry: CommitFilesLoadEntry<TFile>) => void;
  isExpanded: (sha: string) => boolean;
  getRevisionKey: () => string;
  readFiles: (sha: string, signal: AbortSignal) => Promise<TFile[] | null>;
  isAbortError: (error: unknown) => boolean;
  desktopOnlyMessage: string;
  formatError: (error: unknown) => string;
  onError?: (error: unknown) => void;
}

/**
 * Independent per-commit AbortController manager for commit-file expansion.
 * Expanding commit B never cancels commit A's in-flight load, while collapsing a
 * commit or switching/releasing the repository aborts its controller and always
 * clears `entry.loading` so rows never get permanently wedged in loading state.
 */
export function createCommitFilesLoader<TFile>(deps: CommitFilesLoaderDeps<TFile>) {
  const controllers = new Map<string, AbortController>();
  const tokens = new Map<string, number>();
  let nextToken = 0;

  function abort(sha: string): void {
    const existing = controllers.get(sha);
    if (!existing) return;
    controllers.delete(sha);
    existing.abort();
  }

  function abortAll(): void {
    for (const controller of controllers.values()) {
      controller.abort();
    }
    controllers.clear();
  }

  async function load(sha: string): Promise<void> {
    if (sha.trim() === '') return;

    const revisionKey = deps.getRevisionKey();
    const token = ++nextToken;
    tokens.set(sha, token);

    const initial: CommitFilesLoadEntry<TFile> = {
      ...deps.createEntry(sha),
      loading: true,
      error: ''
    };
    deps.setEntry(sha, initial);

    abort(sha);
    const controller = new AbortController();
    controllers.set(sha, controller);
    const { signal } = controller;

    const stillCurrent = () =>
      !signal.aborted &&
      tokens.get(sha) === token &&
      deps.getRevisionKey() === revisionKey &&
      deps.isExpanded(sha) &&
      deps.getEntry(sha) !== undefined;

    try {
      const files = await deps.readFiles(sha, signal);
      if (!stillCurrent()) return;
      const current = deps.getEntry(sha);
      if (!current) return;
      if (!files) {
        Object.assign(current, {
          files: [],
          loaded: false,
          error: deps.desktopOnlyMessage
        });
        return;
      }
      Object.assign(current, { files, loaded: true, error: '' });
    } catch (error) {
      deps.onError?.(error);
      if (!stillCurrent() || deps.isAbortError(error)) return;
      const current = deps.getEntry(sha);
      if (!current) return;
      Object.assign(current, {
        files: [],
        loaded: false,
        error: deps.formatError(error)
      });
    } finally {
      if (controllers.get(sha) === controller) {
        controllers.delete(sha);
      }
      if (tokens.get(sha) === token) {
        tokens.delete(sha);
        if (deps.getRevisionKey() === revisionKey) {
          const current = deps.getEntry(sha);
          if (current) current.loading = false;
        }
      }
    }
  }

  return {
    load,
    abort,
    abortAll
  };
}

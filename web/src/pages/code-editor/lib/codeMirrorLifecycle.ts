/**
 * Deterministic lifecycle owner for a single CodeMirror `EditorView` and its retained
 * tab `EditorState` / view-state caches. Guarantees `view.destroy()` runs exactly once
 * on unmount/dispose and all retained states are evicted cleanly on tab close or cap overflow.
 */

export interface DestroyableEditorView {
  destroy(): void;
}

export interface StoredEditorViewState {
  anchor: number;
  head: number;
  scrollTop: number;
}

export interface CodeMirrorLifecycleHost<TView extends DestroyableEditorView, TState> {
  readonly view: TView | null;
  readonly retainedCount: number;
  readonly viewStateCount: number;
  readonly destroyed: boolean;
  mount(view: TView): void;
  retainState(path: string, state: TState, currentPath: string): string[];
  takeState(path: string): TState | undefined;
  rememberViewState(path: string, viewState: StoredEditorViewState): void;
  getViewState(path: string): StoredEditorViewState | undefined;
  captureViewStates(paths: readonly string[]): Record<string, StoredEditorViewState>;
  disposeTab(path: string): boolean;
  disposeAllTabs(): void;
  destroy(): void;
}

export function createCodeMirrorLifecycleHost<TView extends DestroyableEditorView, TState>(
  retainedStateLimit = 24
): CodeMirrorLifecycleHost<TView, TState> {
  let activeView: TView | null = null;
  let isDestroyed = false;
  const states = new Map<string, TState>();
  const viewStates = new Map<string, StoredEditorViewState>();

  return {
    get view() {
      return activeView;
    },
    get retainedCount() {
      return states.size;
    },
    get viewStateCount() {
      return viewStates.size;
    },
    get destroyed() {
      return isDestroyed;
    },
    mount(view: TView): void {
      if (activeView && activeView !== view) {
        activeView.destroy();
      }
      isDestroyed = false;
      activeView = view;
    },
    retainState(path: string, state: TState, currentPath: string): string[] {
      states.delete(path);
      states.set(path, state);
      const evicted: string[] = [];
      while (states.size > retainedStateLimit) {
        let oldest: string | null = null;
        for (const candidate of states.keys()) {
          if (candidate === currentPath) continue;
          oldest = candidate;
          break;
        }
        if (oldest === null) break;
        states.delete(oldest);
        viewStates.delete(oldest);
        evicted.push(oldest);
      }
      return evicted;
    },
    takeState(path: string): TState | undefined {
      const existing = states.get(path);
      states.delete(path);
      return existing;
    },
    rememberViewState(path: string, viewState: StoredEditorViewState): void {
      viewStates.delete(path);
      viewStates.set(path, viewState);
    },
    getViewState(path: string): StoredEditorViewState | undefined {
      return viewStates.get(path);
    },
    captureViewStates(paths: readonly string[]): Record<string, StoredEditorViewState> {
      const allowed = new Set(paths);
      return Object.fromEntries([...viewStates].filter(([path]) => allowed.has(path)));
    },
    disposeTab(path: string): boolean {
      states.delete(path);
      return viewStates.delete(path);
    },
    disposeAllTabs(): void {
      states.clear();
      viewStates.clear();
    },
    destroy(): void {
      if (activeView) {
        activeView.destroy();
        activeView = null;
      }
      isDestroyed = true;
      states.clear();
      viewStates.clear();
    }
  };
}

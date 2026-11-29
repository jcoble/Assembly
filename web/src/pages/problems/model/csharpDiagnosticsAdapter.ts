/**
 * Bounded per-root native C# diagnostics cache.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/problems/csharpDiagnosticsAdapter.ts`.
 */

import type { RawProblemDiagnostic } from './problemsStore.svelte';

const diagnosticsByRoot = new Map<string, RawProblemDiagnostic[]>();
const rootLimit = 3;
const listeners = new Set<(root: string) => void>();

function normalizedRoot(root: string): string {
  return root.replaceAll('\\', '/').replace(/\/+$/, '');
}

export function recordNativeCsharpDiagnostics(
  root: string,
  diagnostics: RawProblemDiagnostic[]
): void {
  const key = normalizedRoot(root);
  diagnosticsByRoot.delete(key);
  diagnosticsByRoot.set(
    key,
    diagnostics.map((diagnostic) => ({ ...diagnostic }))
  );
  while (diagnosticsByRoot.size > rootLimit) {
    const oldest = diagnosticsByRoot.keys().next().value;
    if (oldest === undefined) break;
    diagnosticsByRoot.delete(oldest);
  }
  for (const listener of listeners) listener(key);
}

export function nativeCsharpDiagnosticsForRoot(root: string): RawProblemDiagnostic[] {
  return diagnosticsByRoot.get(normalizedRoot(root))?.map((diagnostic) => ({ ...diagnostic })) ?? [];
}

export function onNativeCsharpDiagnosticsChanged(listener: (root: string) => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

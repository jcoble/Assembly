/**
 * Imperative Problems loader (`pages/problems/`).
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/problems/problemsService.ts`.
 * Never loads on mount or polls; only runs when explicitly activated or refreshed.
 */

import { BackendGapError } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import { listProblemsForWorkspaceRoot, readProblemsForOpenFile } from '../api/problemsSocket';
import { nativeCsharpDiagnosticsForRoot } from './csharpDiagnosticsAdapter';
import {
  applyProblems,
  beginProblemsLoad,
  failProblemsLoad,
  markProblemsActivated,
  markProblemsUnavailable,
  problemRowFromDiagnostic,
  problemsState,
  setProblemsRoot,
  type ProblemRow,
  type RawProblemDiagnostic
} from './problemsStore.svelte';

let loadedRoot: string | null = null;
const loadScope = createAbortScope();

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function rowsFrom(diagnostics: readonly RawProblemDiagnostic[], root: string): ProblemRow[] {
  const rows: ProblemRow[] = [];
  for (const diagnostic of diagnostics) {
    const row = problemRowFromDiagnostic(diagnostic, root);
    if (row) rows.push(row);
  }
  return rows;
}

export function activateProblems(root: string | null): void {
  const next = (root ?? '').trim() || null;
  const firstTime = !problemsState.activated;
  setProblemsRoot(next);
  markProblemsActivated();
  if (!firstTime && next === loadedRoot) return;
  loadedRoot = next;
  void loadProblems();
}

export async function refreshProblems(root?: string | null): Promise<void> {
  if (root !== undefined) {
    setProblemsRoot((root ?? '').trim() || null);
  }
  markProblemsActivated();
  loadedRoot = problemsState.root;
  await loadProblems();
}

export function resetProblemsActivation(): void {
  loadedRoot = null;
  loadScope.dispose();
}

async function loadProblems(): Promise<void> {
  const signal = loadScope.next();
  const ticket = beginProblemsLoad();
  const root = problemsState.root;
  if (!root) {
    markProblemsUnavailable(ticket, 'Pick a session to see its problems.');
    return;
  }

  try {
    const answer = await listProblemsForWorkspaceRoot(root);
    if (signal.aborted) return;
    if (answer.unavailable) {
      await readProblemsForOpenFile(root, root);
      return;
    }
    applyProblems(
      ticket,
      rowsFrom([...answer.diagnostics, ...nativeCsharpDiagnosticsForRoot(root)], root),
      'workspace',
      0
    );
  } catch (error) {
    if (signal.aborted) return;
    if (error instanceof BackendGapError) {
      const localCsharp = nativeCsharpDiagnosticsForRoot(root);
      if (localCsharp.length > 0) {
        applyProblems(ticket, rowsFrom(localCsharp, root), 'workspace', 0);
        return;
      }
      markProblemsUnavailable(
        ticket,
        'Workspace language-server diagnostics are not yet wired on the .NET backend.'
      );
      return;
    }
    failProblemsLoad(ticket, `Could not read problems: ${describeError(error)}`);
  }
}

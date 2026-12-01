/**
 * Imperative Problems loader & live push diagnostics subscriber (`pages/problems/`).
 * Never loads on app startup or polls; loads when activated/refreshed and receives
 * live push updates from `sourceIntelligence-diagnostics`.
 */

import { isSocketAbort, type SourceDiagnosticsUpdateDto } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  listProblemsForWorkspaceRoot,
  readProblemsForOpenFile,
  subscribeWorkspaceProblems
} from '../api/problemsSocket';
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
let loadedMachine: string | null = null;
let unsubscribePush: (() => void) | null = null;
const loadScope = createAbortScope();

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function normalizeRoot(root: string | null | undefined): string | null {
  const trimmed = (root ?? '').trim();
  if (!trimmed) return null;
  return trimmed.length > 1 ? trimmed.replace(/\/+$/, '') : trimmed;
}

function normalizeMachine(machine: string | null | undefined): string | null {
  const trimmed = (machine ?? '').trim();
  if (!trimmed || trimmed.toLowerCase() === 'local') return null;
  return trimmed;
}

function rowsFrom(diagnostics: readonly RawProblemDiagnostic[], root: string): ProblemRow[] {
  const rows: ProblemRow[] = [];
  for (const diagnostic of diagnostics) {
    const row = problemRowFromDiagnostic(diagnostic, root);
    if (row) rows.push(row);
  }
  return rows;
}

function applyPushedUpdate(update: SourceDiagnosticsUpdateDto): void {
  const currentRoot = normalizeRoot(problemsState.root);
  if (!currentRoot || !problemsState.activated) return;
  if (normalizeRoot(update.root) !== currentRoot) return;
  const pushedMachine = normalizeMachine(update.machine);
  if (pushedMachine !== loadedMachine) return;
  const raw: RawProblemDiagnostic[] = (update.diagnostics ?? []).map((item) => ({
    path: item.path ?? null,
    severity: item.severity,
    message: item.message,
    line: item.line,
    column: item.column,
    source: item.source ?? undefined
  }));
  const ticket = problemsState.requestId;
  applyProblems(
    ticket,
    rowsFrom([...raw, ...nativeCsharpDiagnosticsForRoot(currentRoot)], currentRoot),
    'workspace',
    0
  );
}

function ensurePushSubscription(): void {
  if (unsubscribePush) return;
  unsubscribePush = subscribeWorkspaceProblems((event) => {
    if (event.type === 'state') {
      for (const entry of event.items) {
        if (entry.item) applyPushedUpdate(entry.item);
      }
    } else if (event.type === 'change' && event.item) {
      applyPushedUpdate(event.item);
    }
  });
}

export function activateProblems(root: string | null, machine?: string | null): void {
  const nextRoot = normalizeRoot(root);
  const nextMachine = normalizeMachine(machine);
  const firstTime = !problemsState.activated;
  setProblemsRoot(nextRoot);
  markProblemsActivated();
  ensurePushSubscription();
  if (!firstTime && nextRoot === loadedRoot && nextMachine === loadedMachine) return;
  loadedRoot = nextRoot;
  loadedMachine = nextMachine;
  void loadProblems();
}

export async function refreshProblems(
  root?: string | null,
  machine?: string | null
): Promise<void> {
  if (root !== undefined) {
    setProblemsRoot(normalizeRoot(root));
  }
  if (machine !== undefined) {
    loadedMachine = normalizeMachine(machine);
  }
  markProblemsActivated();
  ensurePushSubscription();
  loadedRoot = normalizeRoot(problemsState.root);
  await loadProblems();
}

export function resetProblemsActivation(): void {
  loadedRoot = null;
  loadedMachine = null;
  unsubscribePush?.();
  unsubscribePush = null;
  loadScope.dispose();
}

export async function loadProblemsForFile(
  path: string,
  root: string,
  machine?: string | null
): Promise<ProblemRow[]> {
  const normalizedMachine = normalizeMachine(machine);
  const diagnostics = await readProblemsForOpenFile(path, root, {
    ...(normalizedMachine ? { machine: normalizedMachine } : {})
  });
  return rowsFrom(diagnostics, root);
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
    const answer = await listProblemsForWorkspaceRoot(root, {
      ...(loadedMachine ? { machine: loadedMachine } : {}),
      signal
    });
    if (signal.aborted) return;
    if (answer.unavailable) {
      markProblemsUnavailable(ticket, 'Language-server diagnostics are unavailable for this workspace.');
      return;
    }
    applyProblems(
      ticket,
      rowsFrom([...answer.diagnostics, ...nativeCsharpDiagnosticsForRoot(root)], root),
      'workspace',
      0
    );
  } catch (error) {
    if (signal.aborted || isSocketAbort(error)) return;
    failProblemsLoad(ticket, `Could not read problems: ${describeError(error)}`);
  }
}

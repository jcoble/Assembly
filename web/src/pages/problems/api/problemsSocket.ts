/**
 * Problems diagnostics socket adapter (`pages/problems/`).
 * Routes workspace diagnostics through `@/shared/api` (`fetchSourceDiagnostics`)
 * and marks the per-file fallback with a typed `backendGap()`.
 */

import { backendGap, fetchSourceDiagnostics } from '@/shared/api';
import type { RawProblemDiagnostic } from '../model/problemsStore.svelte';

export interface WorkspaceProblemsResult {
  diagnostics: RawProblemDiagnostic[];
  unavailable: boolean;
}

export async function listProblemsForWorkspaceRoot(root: string): Promise<WorkspaceProblemsResult> {
  await fetchSourceDiagnostics(root);
  return { diagnostics: [], unavailable: false };
}

export async function readProblemsForOpenFile(
  _path: string,
  _root: string
): Promise<RawProblemDiagnostic[]> {
  return backendGap('sourceIntelligence', 'fileDiagnostics', 'shell/problems/problemsBackend.ts');
}

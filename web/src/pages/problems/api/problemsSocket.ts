/**
 * Live `.NET` WebSocket diagnostics adapter (`pages/problems/`).
 * Routes workspace diagnostics through `@/shared/api` (`fetchSourceDiagnostics` /
 * `subscribeSourceDiagnostics`) and per-file diagnostics through `sourceIntelligence/fileDiagnostics`.
 */

import {
  fetchSourceDiagnostics,
  socketClient,
  subscribeSourceDiagnostics,
  type SourceDiagnosticsUpdateDto,
  type SourceTargetRouteOptions,
  type TopicEvent
} from '@/shared/api';
import type { RawProblemDiagnostic } from '../model/problemsStore.svelte';

export interface WorkspaceProblemsResult {
  diagnostics: RawProblemDiagnostic[];
  unavailable: boolean;
}

export async function listProblemsForWorkspaceRoot(
  root: string,
  options: SourceTargetRouteOptions = {}
): Promise<WorkspaceProblemsResult> {
  const result = await fetchSourceDiagnostics(root, options);
  return {
    diagnostics: (result.diagnostics ?? []).map((item) => ({
      path: item.path ?? null,
      severity: item.severity,
      message: item.message,
      line: item.line,
      column: item.column,
      source: item.source ?? undefined
    })),
    unavailable: Boolean(result.unavailable)
  };
}

export async function readProblemsForOpenFile(
  path: string,
  root: string,
  options: SourceTargetRouteOptions & { language?: string; content?: string } = {}
): Promise<RawProblemDiagnostic[]> {
  const { language, content, machine, session, signal, key } = options;
  const items = await socketClient.call<RawProblemDiagnostic[]>(
    'sourceIntelligence',
    'fileDiagnostics',
    {
      root,
      path,
      ...(language ? { language } : {}),
      ...(content !== undefined ? { content } : {}),
      ...(machine ? { machine } : {}),
      ...(session ? { session } : {})
    },
    { signal, key: key ?? `problems:fileDiag:${machine ?? 'local'}:${path}` }
  );
  return items ?? [];
}

export function subscribeWorkspaceProblems(
  listener: (event: TopicEvent<SourceDiagnosticsUpdateDto>) => void
): () => void {
  return subscribeSourceDiagnostics(listener);
}

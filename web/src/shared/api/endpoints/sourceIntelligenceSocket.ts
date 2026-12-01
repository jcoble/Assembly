import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export type LanguageServerId = 'csharp' | 'typescript' | 'rust';

export interface LanguageServersToggleResult {
  enabled: boolean;
  stoppedServers: number;
  message: string;
}

export interface LanguageServerToggleResult {
  language: LanguageServerId;
  enabled: boolean;
  stoppedServers: number;
  message: string;
}

export type SourceDiagnosticSeverityDto = 'error' | 'warning' | 'info' | 'hint';

export interface SourceDiagnosticDto {
  severity: SourceDiagnosticSeverityDto;
  message: string;
  line: number;
  column: number;
  source?: string | null;
  path?: string | null;
}

export interface WorkspaceDiagnosticsResultDto {
  diagnostics: SourceDiagnosticDto[];
  unavailable: boolean;
}

export interface SourceDiagnosticsUpdateDto {
  root: string;
  diagnostics: SourceDiagnosticDto[];
  machine?: string | null;
}

export interface SourceReferenceCountResultDto {
  counts: Record<string, number>;
  approximate: boolean;
  scannedFiles: number;
  elapsedMs: number;
}

export interface SourceTargetRouteOptions {
  machine?: string;
  session?: string;
  signal?: AbortSignal;
  key?: string;
}

export async function fetchSourceDiagnostics(
  root: string,
  options: SourceTargetRouteOptions = {}
): Promise<WorkspaceDiagnosticsResultDto> {
  const { machine, session, signal, key } = options;
  return await socketClient.call<WorkspaceDiagnosticsResultDto>(
    'sourceIntelligence',
    'diagnostics',
    {
      root,
      ...(machine ? { machine } : {}),
      ...(session ? { session } : {})
    },
    { signal, key: key ?? `si:diagnostics:${machine ?? 'local'}:${root}` }
  );
}

export function subscribeSourceDiagnostics(
  listener: (event: TopicEvent<SourceDiagnosticsUpdateDto>) => void
): () => void {
  return socketClient.subscribe<SourceDiagnosticsUpdateDto>('sourceIntelligence-diagnostics', listener);
}

export async function fetchSourceReferenceCounts(
  root: string,
  symbolNames: string[],
  options: SourceTargetRouteOptions & { path?: string; deadlineMs?: number } = {}
): Promise<SourceReferenceCountResultDto> {
  const { path, deadlineMs, machine, session, signal, key } = options;
  return await socketClient.call<SourceReferenceCountResultDto>(
    'sourceIntelligence',
    'referenceCounts',
    {
      root,
      symbolNames,
      ...(path ? { path } : {}),
      ...(deadlineMs !== undefined ? { deadlineMs } : {}),
      ...(machine ? { machine } : {}),
      ...(session ? { session } : {})
    },
    { signal, key }
  );
}

export async function closeSourceDocument(
  root: string,
  path: string,
  options: SourceTargetRouteOptions & { language?: string } = {}
): Promise<{ closed: boolean }> {
  const { language, machine, session, signal, key } = options;
  return await socketClient.call<{ closed: boolean }>(
    'sourceIntelligence',
    'closeDocument',
    {
      root,
      path,
      ...(language ? { language } : {}),
      ...(machine ? { machine } : {}),
      ...(session ? { session } : {})
    },
    { signal, key }
  );
}

export async function setLanguageServersEnabled(
  enabled: boolean,
  options: { signal?: AbortSignal } = {}
): Promise<LanguageServersToggleResult> {
  return await socketClient.call<LanguageServersToggleResult>(
    'sourceIntelligence',
    'setLanguageServersEnabled',
    { enabled },
    options
  );
}

export async function setLanguageServerEnabled(
  id: LanguageServerId,
  enabled: boolean,
  options: { signal?: AbortSignal } = {}
): Promise<LanguageServerToggleResult> {
  return await socketClient.call<LanguageServerToggleResult>(
    'sourceIntelligence',
    'setLanguageServerEnabled',
    { language: id, enabled },
    options
  );
}

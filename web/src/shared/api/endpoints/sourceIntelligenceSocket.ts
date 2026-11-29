import { backendGap } from '../socket/backendGap';
import { socketClient } from '../socket/socketClient';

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

export async function fetchSourceDiagnostics(_root: string): Promise<never> {
  return backendGap('sourceIntelligence', 'diagnostics', 'shell/problems/problemsService.ts');
}

export async function fetchSourceReferenceCounts(_root: string, _path: string): Promise<never> {
  return backendGap('sourceIntelligence', 'referenceCounts', 'shell/files/editor/referenceCountBatcher.ts');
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

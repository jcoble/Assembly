import { backendGap } from '../socket/backendGap';

export type LanguageServerId = 'csharp' | 'typescript' | 'rust';

export async function fetchSourceDiagnostics(_root: string): Promise<never> {
  return backendGap('sourceIntelligence', 'diagnostics', 'shell/problems/problemsService.ts');
}

export async function fetchSourceReferenceCounts(_root: string, _path: string): Promise<never> {
  return backendGap('sourceIntelligence', 'referenceCounts', 'shell/files/editor/referenceCountBatcher.ts');
}

export async function setLanguageServersEnabled(_enabled: boolean): Promise<never> {
  return backendGap('sourceIntelligence', 'setLanguageServersEnabled', 'shell/files/editor/sourceIntelligence.ts');
}

export async function setLanguageServerEnabled(_id: LanguageServerId, _enabled: boolean): Promise<never> {
  return backendGap('sourceIntelligence', 'setLanguageServerEnabled', 'shell/files/editor/sourceIntelligence.ts');
}

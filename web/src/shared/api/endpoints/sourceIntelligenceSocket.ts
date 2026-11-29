import { backendGap } from '../socket/backendGap';

export async function fetchSourceDiagnostics(_root: string): Promise<never> {
  return backendGap('sourceIntelligence', 'diagnostics', 'shell/problems/problemsService.ts');
}

export async function fetchSourceReferenceCounts(_root: string, _path: string): Promise<never> {
  return backendGap('sourceIntelligence', 'referenceCounts', 'shell/files/editor/referenceCountBatcher.ts');
}

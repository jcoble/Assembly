/**
 * Pure CodeLens keys, reference count formatting, and fixed .NET workspace action descriptors.
 * Combines `sourceCodeLensKeys.ts` and `workspaceCodeLens.ts` from `mac-command-bar`.
 */

export interface SourceCodeLensSpot {
  symbolName: string;
  line: number;
  column: number;
}

export const sourceCodeLensIdPrefix = 'mcb-ref-count';

export function sourceCodeLensCountKey(modelUri: string, spot: SourceCodeLensSpot): string {
  return `${modelUri}::${spot.line}:${spot.symbolName}`;
}

export function formatSourceCodeLensTitle(count: number, atLeast: boolean): string {
  const word = count === 1 ? 'reference' : 'references';
  return atLeast ? `at least ${count} ${word}` : `${count} ${word}`;
}

export type DotnetWorkspaceAction = 'build' | 'test';

export interface WorkspaceCommandSessionRequest {
  id: string;
  cwd: string;
  script: string;
  title: string;
}

export const dotnetWorkspaceLensTitles: Record<DotnetWorkspaceAction, string> = {
  build: 'Build workspace',
  test: 'Test workspace'
};

const dotnetWorkspaceScripts: Record<DotnetWorkspaceAction, string> = {
  build: 'dotnet build --nologo',
  test: 'dotnet test --nologo'
};

export function dotnetWorkspaceSessionRequest(
  action: DotnetWorkspaceAction,
  projectRoot: string
): WorkspaceCommandSessionRequest {
  const cwd = projectRoot.trim();
  if (!cwd) throw new Error('A .NET workspace needs a project folder.');
  const normalized = cwd.replaceAll('\\', '/').replace(/\/+$/, '');
  const name = normalized.split('/').filter(Boolean).at(-1) ?? 'workspace';
  return {
    id: `dotnet-${action}:${cwd}`,
    cwd,
    script: dotnetWorkspaceScripts[action],
    title: `${action === 'build' ? 'Build' : 'Test'} ${name}`
  };
}

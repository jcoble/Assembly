/**
 * Editor status-bar language intelligence mirror + workspaceKey normalization.
 * Combines `languageIntelligenceBar.svelte.ts` and `languageIntelligenceMode.ts`.
 */

export function workspaceKey(root: string): string {
  const trimmed = root.trim();
  if (trimmed.length <= 1) return trimmed;
  return trimmed.replace(/\/+$/, '');
}

export interface LanguageIntelligenceBarState {
  language: string | null;
  status: unknown;
  fullMode: boolean;
  busy: boolean;
  hasProject: boolean;
  title: string;
}

const EMPTY: LanguageIntelligenceBarState = {
  language: null,
  status: null,
  fullMode: false,
  busy: false,
  hasProject: false,
  title: ''
};

export const languageIntelligenceBar = $state<LanguageIntelligenceBarState>({ ...EMPTY });

export function publishLanguageIntelligenceBar(next: LanguageIntelligenceBarState): void {
  languageIntelligenceBar.language = next.language;
  languageIntelligenceBar.status = next.status;
  languageIntelligenceBar.fullMode = next.fullMode;
  languageIntelligenceBar.busy = next.busy;
  languageIntelligenceBar.hasProject = next.hasProject;
  languageIntelligenceBar.title = next.title;
}

export function clearLanguageIntelligenceBar(): void {
  publishLanguageIntelligenceBar({ ...EMPTY });
}

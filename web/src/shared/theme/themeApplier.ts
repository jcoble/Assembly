/**
 * themeApplier.ts — applying a theme live across the chrome (`--color-*` tokens
 * and `data-theme`), registered code editor appliers, and terminal appliers.
 *
 * Pure shared layer module: owns DOM token painting and surface callbacks only;
 * preference persistence lives in `@/shared/config` (`appSettingsStore`).
 */

import {
  DEFAULT_THEME_ID,
  getTheme,
  listThemes,
  type ShellTheme
} from './themeRegistry.ts';
import type { ThemeMode } from './themeMode.ts';

/** A function that repaints one surface (editor or terminal). */
export type ThemeApplier = (theme: ShellTheme) => void;

export type ApplyThemeOptions = {
  /** Optional explicit shell root element in addition to `document.documentElement`. */
  root?: HTMLElement | null;
};

let current: ShellTheme = getTheme(DEFAULT_THEME_ID);

const monacoAppliers = new Set<ThemeApplier>();
const terminalAppliers = new Set<ThemeApplier>();

/** The theme in force right now. */
export function currentTheme(): ShellTheme {
  return current;
}

/** The id of the theme in force right now. */
export function currentThemeId(): string {
  return current.id;
}

/** The roster, ready for a chooser: `{ value, label, description }` per theme. */
export function themeChoices(): Array<{ value: string; label: string; description: string }> {
  return listThemes().map((theme) => ({
    value: theme.id,
    label: theme.label,
    description: theme.description
  }));
}

function runApplier(applier: ThemeApplier, theme: ShellTheme, surface: string): void {
  try {
    applier(theme);
  } catch (error) {
    console.warn(`Could not repaint the ${surface} for the ${theme.label} theme.`, error);
  }
}

/** Register a code-editor theme applier; invoked immediately with the current theme. */
export function registerMonacoApplier(applier: ThemeApplier): () => void {
  monacoAppliers.add(applier);
  runApplier(applier, current, 'code editor');
  return () => {
    monacoAppliers.delete(applier);
  };
}

/** Register a terminal theme applier; invoked immediately with the current theme. */
export function registerTerminalApplier(applier: ThemeApplier): () => void {
  terminalAppliers.add(applier);
  runApplier(applier, current, 'terminals');
  return () => {
    terminalAppliers.delete(applier);
  };
}

function paint(element: HTMLElement, theme: ShellTheme): void {
  for (const [name, value] of Object.entries(theme.tokens)) {
    element.style.setProperty(name, value);
  }
}

function paintTargets(root: HTMLElement | null | undefined): HTMLElement[] {
  if (typeof document === 'undefined') return [];
  const targets: HTMLElement[] = [document.documentElement];
  const shell = root ?? document.querySelector<HTMLElement>('.next-shell');
  if (shell && shell !== document.documentElement) targets.push(shell);
  return targets;
}

/** Remove inline theme tokens previously painted onto the document root. */
export function clearTheme(root?: HTMLElement | null): void {
  for (const target of paintTargets(root)) {
    for (const name of Object.keys(current.tokens)) {
      target.style.removeProperty(name);
    }
  }
}

/**
 * Switch to a theme: sets `data-theme`, paints all `--color-*` tokens onto the
 * document root, and notifies registered editor/terminal appliers.
 */
export function applyTheme(themeId: unknown, options: ApplyThemeOptions = {}): ShellTheme {
  const theme = getTheme(themeId);
  current = theme;

  if (typeof document !== 'undefined') {
    document.documentElement.dataset.theme = theme.id;
  }
  for (const target of paintTargets(options.root)) paint(target, theme);
  for (const applier of monacoAppliers) runApplier(applier, theme, 'code editor');
  for (const applier of terminalAppliers) runApplier(applier, theme, 'terminals');

  return theme;
}

/** Applies a ThemeMode onto the document and registered surfaces. */
export function applyThemeMode(mode: ThemeMode): void {
  applyTheme(mode);
}

/** Forget every registered applier (for tests / HMR). */
export function resetThemeAppliers(): void {
  monacoAppliers.clear();
  terminalAppliers.clear();
}

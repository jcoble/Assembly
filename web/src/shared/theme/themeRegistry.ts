/**
 * themeRegistry.ts — the app's themes, each one complete: CSS tokens, editor
 * syntax palette, and terminal palette.
 *
 * Glass is the hybrid shell default (matching `assemblyTheme.css` `:root[data-theme='glass']`).
 * Assembly, Houston, Dracula, Tokyo Night, Graphite, and ThemeMirror entries
 * set the same token names so switching themes live repaints the entire shell.
 *
 * Plain data only: no DOM, no store, no Svelte runes. Applying a theme is
 * `themeApplier.ts`'s job.
 */

import {
  ASSEMBLY_TERMINAL,
  DRACULA_TERMINAL,
  GLASS_TERMINAL,
  GRAPHITE_TERMINAL,
  HOUSTON_TERMINAL,
  TOKYO_NIGHT_TERMINAL
} from './terminalPalettes.ts';
import {
  DRACULA_MONACO,
  HOUSTON_MONACO,
  type MonacoThemeDefinition,
  type TerminalTheme
} from './themeRegistryPalettes.ts';

export type { MonacoThemeDefinition, MonacoTokenRule, TerminalTheme } from './themeRegistryPalettes.ts';

/** The custom property names a theme sets, mapped to their colors. */
export type ThemeTokens = Record<string, string>;

/** One complete theme. */
export type ShellTheme = {
  id: string;
  /** What the chooser calls it. */
  label: string;
  /** One line under the name, in plain words. */
  description: string;
  tokens: ThemeTokens;
  monaco: MonacoThemeDefinition;
  terminal: TerminalTheme;
};

export const PALETTE_TOKEN_NAMES = [
  '--color-canvas',
  '--color-bg',
  '--color-surface',
  '--color-surface-solid',
  '--color-elevated',
  '--color-rail',
  '--color-overlay',
  '--color-glass-highlight',
  '--glass-blur',
  '--color-text',
  '--color-text-2',
  '--color-text-3',
  '--color-disabled-text',
  '--color-accent',
  '--color-border',
  '--color-field-border',
  '--color-focus',
  '--color-focus-solid',
  '--color-selected',
  '--color-selected-border',
  '--color-hover',
  '--color-live',
  '--color-good',
  '--color-bad',
  '--color-attention',
  '--color-idle',
  '--color-status-idle',
  '--color-merged',
  '--color-on-accent',
  '--color-live-bg',
  '--color-good-bg',
  '--color-bad-bg',
  '--color-bad-bg-strong',
  '--color-attention-bg',
  '--color-scrim',
  '--color-text-selection'
] as const;

export const CHROME_TOKEN_NAMES = [
  '--color-section-header-text',
  '--color-section-focus-ring',
  '--color-tab-unfocused-surface',
  '--color-tab-unfocused-text'
] as const;

/** Every custom property name a theme is responsible for. */
export const TOKEN_NAMES: string[] = [...PALETTE_TOKEN_NAMES, ...CHROME_TOKEN_NAMES];

const GLASS: ShellTheme = {
  id: 'glass',
  label: 'Glass',
  description: 'Translucent glass surfaces on a dark canvas. The default.',
  tokens: {
    '--color-canvas': '#000000',
    '--color-bg': '#000000',
    '--color-surface': '#181a1f',
    '--color-surface-solid': '#181a1f',
    '--color-elevated': 'rgba(38, 41, 50, 0.88)',
    '--color-rail': '#17191e',
    '--color-overlay': 'rgba(30, 33, 41, 0.96)',
    '--color-glass-highlight': 'rgba(255, 255, 255, 0.07)',
    '--glass-blur': 'blur(22px) saturate(165%)',
    '--color-text': '#f3f5f8',
    '--color-text-2': '#a7aebd',
    '--color-text-3': '#6f7685',
    '--color-disabled-text': '#595f6d',
    '--color-accent': '#1ed760',
    '--color-border': 'rgba(255, 255, 255, 0.09)',
    '--color-field-border': 'rgba(255, 255, 255, 0.13)',
    '--color-focus': 'rgba(30, 215, 96, 0.42)',
    '--color-focus-solid': '#1ed760',
    '--color-selected': 'rgba(255, 255, 255, 0.11)',
    '--color-selected-border': '#1ed760',
    '--color-hover': 'rgba(255, 255, 255, 0.06)',
    '--color-live': '#54b9ff',
    '--color-good': '#1ed760',
    '--color-bad': '#ff6d91',
    '--color-attention': '#f5b95b',
    '--color-idle': '#a7aebd',
    '--color-status-idle': '#a7aebd',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#09110c',
    '--color-live-bg': 'rgba(84, 185, 255, 0.14)',
    '--color-good-bg': 'rgba(30, 215, 96, 0.14)',
    '--color-bad-bg': 'rgba(255, 109, 145, 0.14)',
    '--color-bad-bg-strong': 'rgba(255, 109, 145, 0.22)',
    '--color-attention-bg': 'rgba(245, 185, 91, 0.16)',
    '--color-scrim': 'rgba(6, 8, 12, 0.56)',
    '--color-text-selection': 'rgba(84, 185, 255, 0.45)',
    '--color-section-header-text': '#a7aebd',
    '--color-section-focus-ring': '#1ed760',
    '--color-tab-unfocused-surface': '#181a1f',
    '--color-tab-unfocused-text': '#a7aebd'
  },
  monaco: { ...HOUSTON_MONACO, id: 'glass' },
  terminal: GLASS_TERMINAL
};

const ASSEMBLY: ShellTheme = {
  id: 'assembly',
  label: 'Assembly',
  description: 'Near-black surfaces with a green accent.',
  tokens: {
    '--color-canvas': '#000000',
    '--color-bg': '#000000',
    '--color-surface': '#121212',
    '--color-surface-solid': '#181818',
    '--color-elevated': '#1f1f1f',
    '--color-rail': '#121212',
    '--color-overlay': '#282828',
    '--color-glass-highlight': 'rgba(255, 255, 255, 0.05)',
    '--glass-blur': 'none',
    '--color-text': '#f5f5f5',
    '--color-text-2': '#a7a7a7',
    '--color-text-3': '#6e6e6e',
    '--color-disabled-text': '#6e6e6e',
    '--color-accent': '#1ed760',
    '--color-border': 'rgba(255, 255, 255, 0.08)',
    '--color-field-border': 'rgba(255, 255, 255, 0.1)',
    '--color-focus': 'rgba(30, 215, 96, 0.45)',
    '--color-focus-solid': '#1ed760',
    '--color-selected': '#2f2f2f',
    '--color-selected-border': '#1ed760',
    '--color-hover': '#242424',
    '--color-live': '#6fb6ff',
    '--color-good': '#1ed760',
    '--color-bad': '#f15e6c',
    '--color-attention': '#f3c969',
    '--color-idle': '#a7a7a7',
    '--color-status-idle': '#a7a7a7',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#06140b',
    '--color-live-bg': 'rgba(111, 182, 255, 0.12)',
    '--color-good-bg': 'rgba(30, 215, 96, 0.12)',
    '--color-bad-bg': 'rgba(241, 94, 108, 0.12)',
    '--color-bad-bg-strong': 'rgba(241, 94, 108, 0.2)',
    '--color-attention-bg': 'rgba(243, 201, 105, 0.12)',
    '--color-scrim': 'rgba(0, 0, 0, 0.6)',
    '--color-text-selection': 'rgba(255, 56, 152, 0.6)',
    '--color-section-header-text': '#a7a7a7',
    '--color-section-focus-ring': '#1ed760',
    '--color-tab-unfocused-surface': '#121212',
    '--color-tab-unfocused-text': '#a7a7a7'
  },
  monaco: { ...HOUSTON_MONACO, id: 'assembly' },
  terminal: ASSEMBLY_TERMINAL
};

const HOUSTON: ShellTheme = {
  id: 'houston',
  label: 'Houston',
  description: 'Astro’s Houston palette: cool greys and mint.',
  tokens: {
    '--color-canvas': '#101216',
    '--color-bg': '#101216',
    '--color-surface': '#17191e',
    '--color-surface-solid': '#17191e',
    '--color-elevated': '#1e2127',
    '--color-rail': '#17191e',
    '--color-overlay': '#2a2d34',
    '--color-glass-highlight': 'rgba(238, 240, 249, 0.05)',
    '--glass-blur': 'none',
    '--color-text': '#eef0f9',
    '--color-text-2': '#a0a6b4',
    '--color-text-3': '#6c707b',
    '--color-disabled-text': '#6c707b',
    '--color-accent': '#4bf3c8',
    '--color-border': 'rgba(238, 240, 249, 0.08)',
    '--color-field-border': 'rgba(238, 240, 249, 0.11)',
    '--color-focus': 'rgba(75, 243, 200, 0.45)',
    '--color-focus-solid': '#4bf3c8',
    '--color-selected': '#2f333c',
    '--color-selected-border': '#4bf3c8',
    '--color-hover': '#23262d',
    '--color-live': '#54b9ff',
    '--color-good': '#4bf3c8',
    '--color-bad': '#ff6d91',
    '--color-attention': '#ffd493',
    '--color-idle': '#a0a6b4',
    '--color-status-idle': '#a0a6b4',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#0e1013',
    '--color-live-bg': 'rgba(84, 185, 255, 0.12)',
    '--color-good-bg': 'rgba(75, 243, 200, 0.12)',
    '--color-bad-bg': 'rgba(255, 109, 145, 0.12)',
    '--color-bad-bg-strong': 'rgba(255, 109, 145, 0.2)',
    '--color-attention-bg': 'rgba(255, 212, 147, 0.12)',
    '--color-scrim': 'rgba(0, 0, 0, 0.6)',
    '--color-text-selection': 'rgba(84, 185, 255, 0.5)',
    '--color-section-header-text': '#a0a6b4',
    '--color-section-focus-ring': '#4bf3c8',
    '--color-tab-unfocused-surface': '#17191e',
    '--color-tab-unfocused-text': '#a0a6b4'
  },
  monaco: HOUSTON_MONACO,
  terminal: HOUSTON_TERMINAL
};

const DRACULA: ShellTheme = {
  id: 'dracula',
  label: 'Dracula',
  description: 'Dracula’s purple and pink, across the whole app.',
  tokens: {
    '--color-canvas': '#191a21',
    '--color-bg': '#191a21',
    '--color-surface': '#282a36',
    '--color-surface-solid': '#282a36',
    '--color-elevated': '#30323f',
    '--color-rail': '#21222c',
    '--color-overlay': '#343746',
    '--color-glass-highlight': 'rgba(248, 248, 242, 0.05)',
    '--glass-blur': 'none',
    '--color-text': '#f8f8f2',
    '--color-text-2': '#a3a8c6',
    '--color-text-3': '#74788f',
    '--color-disabled-text': '#74788f',
    '--color-accent': '#bd93f9',
    '--color-border': 'rgba(98, 114, 164, 0.3)',
    '--color-field-border': 'rgba(98, 114, 164, 0.4)',
    '--color-focus': 'rgba(189, 147, 249, 0.45)',
    '--color-focus-solid': '#bd93f9',
    '--color-selected': '#44475a',
    '--color-selected-border': '#bd93f9',
    '--color-hover': '#343746',
    '--color-live': '#8be9fd',
    '--color-good': '#50fa7b',
    '--color-bad': '#ff5555',
    '--color-attention': '#f1fa8c',
    '--color-idle': '#a3a8c6',
    '--color-status-idle': '#a3a8c6',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#282a36',
    '--color-live-bg': 'rgba(139, 233, 253, 0.12)',
    '--color-good-bg': 'rgba(80, 250, 123, 0.12)',
    '--color-bad-bg': 'rgba(255, 85, 85, 0.12)',
    '--color-bad-bg-strong': 'rgba(255, 85, 85, 0.2)',
    '--color-attention-bg': 'rgba(241, 250, 140, 0.12)',
    '--color-scrim': 'rgba(0, 0, 0, 0.6)',
    '--color-text-selection': 'rgba(255, 121, 198, 0.6)',
    '--color-section-header-text': '#a3a8c6',
    '--color-section-focus-ring': '#bd93f9',
    '--color-tab-unfocused-surface': '#282a36',
    '--color-tab-unfocused-text': '#a3a8c6'
  },
  monaco: DRACULA_MONACO,
  terminal: DRACULA_TERMINAL
};

const TOKYO_NIGHT: ShellTheme = {
  id: 'tokyo-night',
  label: 'Tokyo Night',
  description: 'Deep navy surfaces with a soft blue accent.',
  tokens: {
    '--color-canvas': '#16161e',
    '--color-bg': '#16161e',
    '--color-surface': '#1a1b26',
    '--color-surface-solid': '#1a1b26',
    '--color-elevated': '#20222f',
    '--color-rail': '#1a1b26',
    '--color-overlay': '#24283b',
    '--color-glass-highlight': 'rgba(192, 202, 245, 0.05)',
    '--glass-blur': 'none',
    '--color-text': '#c0caf5',
    '--color-text-2': '#9aa5ce',
    '--color-text-3': '#69718e',
    '--color-disabled-text': '#69718e',
    '--color-accent': '#7aa2f7',
    '--color-border': 'rgba(169, 177, 214, 0.1)',
    '--color-field-border': 'rgba(169, 177, 214, 0.14)',
    '--color-focus': 'rgba(122, 162, 247, 0.45)',
    '--color-focus-solid': '#7aa2f7',
    '--color-selected': '#292e42',
    '--color-selected-border': '#7aa2f7',
    '--color-hover': '#242838',
    '--color-live': '#7dcfff',
    '--color-good': '#9ece6a',
    '--color-bad': '#f7768e',
    '--color-attention': '#e0af68',
    '--color-idle': '#9aa5ce',
    '--color-status-idle': '#9aa5ce',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#16161e',
    '--color-live-bg': 'rgba(125, 207, 255, 0.12)',
    '--color-good-bg': 'rgba(158, 206, 106, 0.12)',
    '--color-bad-bg': 'rgba(247, 118, 142, 0.12)',
    '--color-bad-bg-strong': 'rgba(247, 118, 142, 0.2)',
    '--color-attention-bg': 'rgba(224, 175, 104, 0.12)',
    '--color-scrim': 'rgba(0, 0, 0, 0.6)',
    '--color-text-selection': 'rgba(187, 154, 247, 0.55)',
    '--color-section-header-text': '#9aa5ce',
    '--color-section-focus-ring': '#7aa2f7',
    '--color-tab-unfocused-surface': '#1a1b26',
    '--color-tab-unfocused-text': '#9aa5ce'
  },
  monaco: { ...HOUSTON_MONACO, id: 'tokyo-night' },
  terminal: TOKYO_NIGHT_TERMINAL
};

const GRAPHITE: ShellTheme = {
  id: 'graphite',
  label: 'Graphite',
  description: 'Neutral near-black with a monochrome accent.',
  tokens: {
    '--color-canvas': '#09090b',
    '--color-bg': '#09090b',
    '--color-surface': '#141416',
    '--color-surface-solid': '#141416',
    '--color-elevated': '#1c1c1f',
    '--color-rail': '#111113',
    '--color-overlay': '#222225',
    '--color-glass-highlight': 'rgba(255, 255, 255, 0.05)',
    '--glass-blur': 'none',
    '--color-text': '#ededed',
    '--color-text-2': '#8f9096',
    '--color-text-3': '#6a6b70',
    '--color-disabled-text': '#6a6b70',
    '--color-accent': '#ededed',
    '--color-border': 'rgba(255, 255, 255, 0.08)',
    '--color-field-border': 'rgba(255, 255, 255, 0.11)',
    '--color-focus': 'rgba(237, 237, 237, 0.35)',
    '--color-focus-solid': '#ededed',
    '--color-selected': '#2a2a2e',
    '--color-selected-border': '#ededed',
    '--color-hover': '#1f1f23',
    '--color-live': '#7ab8f5',
    '--color-good': '#5fd38d',
    '--color-bad': '#f0616d',
    '--color-attention': '#e8c268',
    '--color-idle': '#8f9096',
    '--color-status-idle': '#8f9096',
    '--color-merged': '#a371f7',
    '--color-on-accent': '#09090b',
    '--color-live-bg': 'rgba(122, 184, 245, 0.12)',
    '--color-good-bg': 'rgba(95, 211, 141, 0.12)',
    '--color-bad-bg': 'rgba(240, 97, 109, 0.12)',
    '--color-bad-bg-strong': 'rgba(240, 97, 109, 0.2)',
    '--color-attention-bg': 'rgba(232, 194, 104, 0.12)',
    '--color-scrim': 'rgba(0, 0, 0, 0.6)',
    '--color-text-selection': 'rgba(232, 194, 104, 0.45)',
    '--color-section-header-text': '#8f9096',
    '--color-section-focus-ring': '#ededed',
    '--color-tab-unfocused-surface': '#141416',
    '--color-tab-unfocused-text': '#8f9096'
  },
  monaco: { ...HOUSTON_MONACO, id: 'graphite' },
  terminal: GRAPHITE_TERMINAL
};

/** The theme the app opens with, and the one every unknown name falls back to. */
export const DEFAULT_THEME_ID = 'glass';

/** ThemeMirror entries keep the Assembly shell and swap only the editor's syntax colors. */
const THEMEMIRROR_THEMES: ShellTheme[] = [
  ['amy', 'Amy'],
  ['ayu-light', 'Ayu Light'],
  ['cobalt', 'Cobalt'],
  ['rose-pine-dawn', 'Rose Pine Dawn'],
  ['tomorrow', 'Tomorrow']
].map(([id, label]) => ({
  ...ASSEMBLY,
  id,
  label,
  description: `${label} CodeMirror syntax theme.`,
  monaco: { ...ASSEMBLY.monaco, id }
}));

/** Every theme, in the order the chooser lists them. */
export const THEMES: ShellTheme[] = [
  GLASS,
  ASSEMBLY,
  HOUSTON,
  DRACULA,
  TOKYO_NIGHT,
  GRAPHITE,
  ...THEMEMIRROR_THEMES
];

const BY_ID = new Map<string, ShellTheme>(THEMES.map((theme) => [theme.id, theme]));

/** Every theme, for a chooser or a palette command. */
export function listThemes(): ShellTheme[] {
  return [...THEMES];
}

/** True when `id` names a theme that exists. */
export function isThemeId(id: unknown): boolean {
  return typeof id === 'string' && BY_ID.has(id);
}

/** Resolves any stored theme id onto a valid shipped theme id. */
export function resolveThemeId(id: unknown): string {
  return isThemeId(id) ? (id as string) : DEFAULT_THEME_ID;
}

/** The theme `id` names, or the default one. Never throws. */
export function getTheme(id: unknown): ShellTheme {
  return BY_ID.get(resolveThemeId(id)) as ShellTheme;
}

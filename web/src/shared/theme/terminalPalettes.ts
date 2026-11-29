import type { ThemeMode } from './themeMode';

export interface TerminalThemePalette {
  background: string;
  foreground: string;
  cursor: string;
  cursorAccent: string;
  selectionBackground: string;
  selectionForeground: string;
  black: string;
  red: string;
  green: string;
  yellow: string;
  blue: string;
  magenta: string;
  cyan: string;
  white: string;
  brightBlack: string;
  brightRed: string;
  brightGreen: string;
  brightYellow: string;
  brightBlue: string;
  brightMagenta: string;
  brightCyan: string;
  brightWhite: string;
}

export const GLASS_TERMINAL: TerminalThemePalette = {
  background: '#181a1f',
  foreground: '#f3f5f8',
  cursor: '#1ed760',
  cursorAccent: '#181a1f',
  selectionBackground: 'rgba(84, 185, 255, 0.4)',
  selectionForeground: '#f3f5f8',
  black: '#262932',
  red: '#ff6d91',
  green: '#1ed760',
  yellow: '#f5b95b',
  blue: '#54b9ff',
  magenta: '#a371f7',
  cyan: '#56d4dd',
  white: '#a7aebd',
  brightBlack: '#6f7685',
  brightRed: '#ff6d91',
  brightGreen: '#1ed760',
  brightYellow: '#f5b95b',
  brightBlue: '#54b9ff',
  brightMagenta: '#a371f7',
  brightCyan: '#56d4dd',
  brightWhite: '#ffffff'
};

export const ASSEMBLY_TERMINAL: TerminalThemePalette = {
  background: '#181818',
  foreground: '#f5f5f5',
  cursor: '#1ed760',
  cursorAccent: '#181818',
  selectionBackground: 'rgba(255, 56, 152, 0.6)',
  selectionForeground: '#f5f5f5',
  black: '#282828',
  red: '#f15e6c',
  green: '#1ed760',
  yellow: '#f3c969',
  blue: '#6fb6ff',
  magenta: '#a371f7',
  cyan: '#56d4dd',
  white: '#a7a7a7',
  brightBlack: '#6e6e6e',
  brightRed: '#f15e6c',
  brightGreen: '#1ed760',
  brightYellow: '#f3c969',
  brightBlue: '#6fb6ff',
  brightMagenta: '#a371f7',
  brightCyan: '#56d4dd',
  brightWhite: '#ffffff'
};

export const HOUSTON_TERMINAL: TerminalThemePalette = {
  background: '#17191e',
  foreground: '#eef0f9',
  cursor: '#4bf3c8',
  cursorAccent: '#17191e',
  selectionBackground: 'rgba(84, 185, 255, 0.5)',
  selectionForeground: '#eef0f9',
  black: '#2a2d34',
  red: '#ff6d91',
  green: '#4bf3c8',
  yellow: '#ffd493',
  blue: '#54b9ff',
  magenta: '#b7afff',
  cyan: '#00daef',
  white: '#a0a6b4',
  brightBlack: '#6c707b',
  brightRed: '#ff6d91',
  brightGreen: '#4bf3c8',
  brightYellow: '#ffd493',
  brightBlue: '#54b9ff',
  brightMagenta: '#b7afff',
  brightCyan: '#00daef',
  brightWhite: '#ffffff'
};

export function terminalThemeForMode(mode: ThemeMode): TerminalThemePalette {
  if (mode === 'assembly') return ASSEMBLY_TERMINAL;
  if (mode === 'houston') return HOUSTON_TERMINAL;
  return GLASS_TERMINAL;
}

import { isThemeId } from './themeRegistry.ts';

export type ThemeMode =
  | 'glass'
  | 'assembly'
  | 'houston'
  | 'dracula'
  | 'tokyo-night'
  | 'graphite'
  | 'amy'
  | 'ayu-light'
  | 'cobalt'
  | 'rose-pine-dawn'
  | 'tomorrow';

export function isThemeMode(value: unknown): value is ThemeMode {
  return isThemeId(value);
}

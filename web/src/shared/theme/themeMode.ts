export type ThemeMode = 'glass' | 'assembly' | 'houston';

export function isThemeMode(value: unknown): value is ThemeMode {
  return value === 'glass' || value === 'assembly' || value === 'houston';
}

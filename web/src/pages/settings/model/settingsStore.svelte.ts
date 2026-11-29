/**
 * settingsStore.svelte.ts — Settings page facade over `@/shared/config`
 * (`appSettingsStore`, persisted via `.NET` `preferences/set`) plus live theme
 * and font application via `@/shared/theme`.
 */

import {
  PROBLEMS_LOCATIONS,
  PROBLEMS_LOCATION_LABELS,
  SETTINGS_SETTING_KEY,
  appSettingsStore,
  defaultSettings,
  disposeSettingsStore,
  resetSettings,
  setSection,
  settings,
  updateSettings,
  type AgentConfigChoice,
  type AgentsSettings,
  type AppearanceSettings,
  type EditorSettings,
  type GeneralSettings,
  type IntelligenceSettings,
  type PanelsSettings,
  type ProblemsLocation,
  type Settings,
  type SettingsSection,
  type TerminalSettings
} from '@/shared/config';
import { applyMonoFont, applyTheme, applyUiFont } from '@/shared/theme';

export {
  PROBLEMS_LOCATIONS,
  PROBLEMS_LOCATION_LABELS,
  SETTINGS_SETTING_KEY,
  appSettingsStore,
  defaultSettings,
  disposeSettingsStore,
  resetSettings,
  setSection,
  settings,
  updateSettings,
  type AgentConfigChoice,
  type AgentsSettings,
  type AppearanceSettings,
  type EditorSettings,
  type GeneralSettings,
  type IntelligenceSettings,
  type PanelsSettings,
  type ProblemsLocation,
  type Settings,
  type SettingsSection,
  type TerminalSettings
};

/** Apply theme immediately across the document and persist via `preferences/set`. */
export function selectTheme(themeId: string): void {
  const theme = applyTheme(themeId);
  if (settings.appearance.themeId !== theme.id) {
    updateSettings('appearance', { themeId: theme.id });
  }
}

/** Apply reading font immediately across the document and persist via `preferences/set`. */
export function selectUiFont(fontId: string): void {
  const font = applyUiFont(fontId);
  if (settings.appearance.uiFontId !== font.id) {
    updateSettings('appearance', { uiFontId: font.id });
  }
}

/** Apply code font immediately across the document and persist via `preferences/set`. */
export function selectMonoFont(fontId: string): void {
  const font = applyMonoFont(fontId);
  if (settings.appearance.monoFontId !== font.id) {
    updateSettings('appearance', { monoFontId: font.id });
  }
}

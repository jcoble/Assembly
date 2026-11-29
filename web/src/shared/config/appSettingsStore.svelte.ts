/**
 * appSettingsStore.svelte.ts — Svelte 5 runes settings store persisted through
 * `.NET` `preferences/set` (`preferencesStore`) under `workbench.settings`
 * while keeping `web.theme` mirrored in sync.
 */

import { isSocketAbort } from '@/shared/api';
import { isThemeMode } from '@/shared/theme';
import { PREFERENCE_KEYS } from './preferenceKeys';
import { preferencesStore } from './preferencesStore.svelte';
import {
  defaultSettings,
  SettingsPersistenceCoordinator,
  type Settings,
  type SettingsSection
} from './appSettingsSchema';

export * from './appSettingsSchema';

class AppSettingsStore {
  settings = $state<Settings>(defaultSettings());
  hydrated = $state(false);
  saveError = $state<string | null>(null);
  #applyingRemote = false;
  #initialSnapshotJson: string;
  #coordinator: SettingsPersistenceCoordinator;
  #disposeAutosave: () => void;

  constructor() {
    this.#initialSnapshotJson = JSON.stringify($state.snapshot(this.settings) as Settings);
    this.#coordinator = new SettingsPersistenceCoordinator(async (snapshot, { signal }) => {
      await preferencesStore.set(PREFERENCE_KEYS.workbenchSettings, snapshot, { signal });
      if (signal.aborted) return;
      if (
        isThemeMode(snapshot.appearance.themeId) &&
        preferencesStore.get(PREFERENCE_KEYS.webTheme) !== snapshot.appearance.themeId
      ) {
        await preferencesStore.set(PREFERENCE_KEYS.webTheme, snapshot.appearance.themeId, { signal });
      }
    });

    this.#disposeAutosave = $effect.root(() => {
      $effect(() => {
        const snapshot = $state.snapshot(this.settings) as Settings;
        if (this.#applyingRemote) return;
        if (!this.hydrated) {
          if (JSON.stringify(snapshot) !== this.#initialSnapshotJson) {
            this.#coordinator.noteLocalMutation();
          }
          return;
        }
        void this.#persistSnapshot(snapshot);
      });
    });
  }

  /** Syncs from `preferencesStore` once the `.NET` `preferences` topic delivers state/changes. */
  syncFromPreferences(): void {
    if (!preferencesStore.loaded) return;
    const raw = preferencesStore.get(PREFERENCE_KEYS.workbenchSettings);
    const fallbackTheme = preferencesStore.get(PREFERENCE_KEYS.webTheme);
    const current = $state.snapshot(this.settings) as Settings;
    const { apply, flushLocal } = this.#coordinator.reconcileRemote(raw, fallbackTheme, current);

    if (apply) {
      this.#applyingRemote = true;
      try {
        for (const key of Object.keys(apply) as SettingsSection[]) {
          this.settings[key] = apply[key] as never;
        }
      } finally {
        this.#applyingRemote = false;
      }
    }

    if (!this.hydrated) {
      this.hydrated = true;
    }

    if (flushLocal) {
      void this.#persistSnapshot($state.snapshot(this.settings) as Settings);
    }
  }

  updateSettings<S extends SettingsSection>(section: S, patch: Partial<Settings[S]>): void {
    this.#coordinator.noteLocalMutation();
    Object.assign(this.settings[section] as object, patch);
  }

  setSection<S extends SettingsSection>(section: S, value: Settings[S]): void {
    this.#coordinator.noteLocalMutation();
    this.settings[section] = value;
  }

  resetSettings(section?: SettingsSection): void {
    this.#coordinator.noteLocalMutation();
    const defaults = defaultSettings();
    if (section) {
      this.settings[section] = defaults[section] as never;
      return;
    }
    for (const key of Object.keys(defaults) as SettingsSection[]) {
      this.settings[key] = defaults[key] as never;
    }
  }

  async #persistSnapshot(snapshot: Settings): Promise<void> {
    try {
      const result = await this.#coordinator.persist(snapshot);
      if (result.error) {
        this.saveError = result.error;
      } else if (result.saved) {
        this.saveError = null;
      }
    } catch (error) {
      if (!isSocketAbort(error)) {
        this.saveError = error instanceof Error ? error.message : String(error);
      }
    }
  }

  dispose(): void {
    this.#disposeAutosave();
    this.#coordinator.dispose();
  }
}

export const appSettingsStore = new AppSettingsStore();
export const settings = appSettingsStore.settings;

export function updateSettings<S extends SettingsSection>(
  section: S,
  patch: Partial<Settings[S]>
): void {
  appSettingsStore.updateSettings(section, patch);
}

export function setSection<S extends SettingsSection>(section: S, value: Settings[S]): void {
  appSettingsStore.setSection(section, value);
}

export function resetSettings(section?: SettingsSection): void {
  appSettingsStore.resetSettings(section);
}

export function disposeSettingsStore(): void {
  appSettingsStore.dispose();
}

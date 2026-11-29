/**
 * utilityModelStore.svelte.ts — shared reactive state for the 5 Utility model
 * rows in Settings so route/vendor/model/key/test controls stay in sync.
 */

import { createAbortScope, presentError } from '@/shared/lib';
import {
  readHelperSettings,
  setHelperKey,
  testHelperConnection,
  writeHelperSettings,
  type HelperRoute,
  type HelperSettingsView,
  type HelperVendor
} from '../api/settingsAuxSocket';

class UtilityModelStore {
  helper = $state<HelperSettingsView>({
    route: 'cli',
    vendor: null,
    model: '',
    hasKey: false,
    modelsByVendor: {}
  });
  helperKey = $state('');
  note = $state<string | null>(null);
  testing = $state(false);
  #scope = createAbortScope();

  async load(): Promise<void> {
    const signal = this.#scope.next();
    try {
      const next = await readHelperSettings(signal);
      if (!signal.aborted) {
        this.helper = next;
        this.note = null;
      }
    } catch (error) {
      if (!signal.aborted) {
        this.note = presentError(error).summary;
      }
    }
  }

  async chooseVendor(value: string, preferredModel?: string): Promise<void> {
    const before = this.helper;
    const vendor = value as HelperVendor;
    const models = this.helper.modelsByVendor[vendor] ?? [];
    const model = preferredModel ?? models[0] ?? this.helper.model;
    this.helper = { ...this.helper, vendor, model };
    this.note = null;
    this.helperKey = '';
    try {
      const next = await writeHelperSettings(
        { vendor, model, route: this.helper.route },
        this.#scope.signal
      );
      this.helper = next;
    } catch (error) {
      this.helper = before;
      this.note = presentError(error).summary;
    }
  }

  async chooseModel(model: string): Promise<void> {
    const before = this.helper;
    this.helper = { ...this.helper, model };
    try {
      const next = await writeHelperSettings(
        { vendor: this.helper.vendor, model, route: this.helper.route },
        this.#scope.signal
      );
      this.helper = next;
    } catch (error) {
      this.helper = before;
      this.note = presentError(error).summary;
    }
  }

  async chooseRoute(value: string, preferredModel?: string): Promise<void> {
    const before = this.helper;
    const route = value as HelperRoute;
    const model = preferredModel ?? this.helper.model;
    this.helper = { ...this.helper, route, model };
    this.note = null;
    try {
      const next = await writeHelperSettings(
        { vendor: this.helper.vendor, model, route },
        this.#scope.signal
      );
      this.helper = next;
    } catch (error) {
      this.helper = before;
      this.note = presentError(error).summary;
    }
  }

  async saveKey(): Promise<void> {
    if (!this.helper.vendor) {
      this.note = 'Choose a service first.';
      return;
    }
    const removing = this.helperKey.trim().length === 0;
    try {
      const result = await setHelperKey(this.helper.vendor, this.helperKey, this.#scope.signal);
      this.helperKey = '';
      this.helper = { ...this.helper, hasKey: result.hasKey };
      this.note = removing ? 'Key removed.' : 'Key saved.';
    } catch (error) {
      this.note = presentError(error).summary;
    }
  }

  async test(): Promise<void> {
    this.testing = true;
    this.note = 'Asking…';
    try {
      const result = await testHelperConnection(this.#scope.signal);
      this.note = result.message;
    } catch (error) {
      this.note = presentError(error).summary;
    } finally {
      this.testing = false;
    }
  }

  dispose(): void {
    this.#scope.dispose();
  }
}

export const utilityModelStore = new UtilityModelStore();

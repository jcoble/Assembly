import { setPreference, subscribePreferences } from '@/shared/api';
import { isThemeMode, type ThemeMode } from '@/shared/theme';
import { PREFERENCE_KEYS } from './preferenceKeys';

function unwrapPreferenceValue(raw: unknown): unknown {
  if (raw && typeof raw === 'object' && 'value' in raw) {
    return (raw as { value: unknown }).value;
  }
  return raw;
}

class PreferencesStore {
  values = $state<Record<string, unknown>>({});
  loaded = $state<boolean>(false);
  theme = $state<ThemeMode>('glass');
  #refCount = 0;
  #unsub: (() => void) | null = null;

  get<T = unknown>(key: string): T | undefined {
    return this.values[key] as T | undefined;
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = subscribePreferences((event) => {
        if (event.type === 'state') {
          const next: Record<string, unknown> = {};
          for (const entry of event.items) {
            next[entry.key] = unwrapPreferenceValue(entry.item);
          }
          this.values = next;
          this.loaded = true;
          this.#syncTheme(next);
        } else if (event.type === 'change') {
          const next = { ...this.values };
          if (event.item === null || event.item === undefined) {
            delete next[event.key];
          } else {
            next[event.key] = unwrapPreferenceValue(event.item);
          }
          this.values = next;
          this.#syncTheme(next);
        }
      });
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
      }
    };
  }

  #syncTheme(map: Record<string, unknown>): void {
    const raw = map[PREFERENCE_KEYS.webTheme];
    if (isThemeMode(raw)) this.theme = raw;
  }

  async set(key: string, value: unknown, options: { signal?: AbortSignal } = {}): Promise<void> {
    this.values = { ...this.values, [key]: value };
    if (key === PREFERENCE_KEYS.webTheme && isThemeMode(value)) {
      this.theme = value;
    }
    await setPreference(key, value, options);
  }
}

export const preferencesStore = new PreferencesStore();

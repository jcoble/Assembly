/**
 * appSettingsSchema.ts — settings shape, defaults, resilient merge, and
 * race/cancellation-safe persistence coordination for `workbench.settings`.
 */

import { createAbortScope, type AbortScope } from '../lib/abortScope.ts';
import { DEFAULT_MONO_FONT_ID } from '../theme/fontRegistry.ts';
import { DEFAULT_THEME_ID, isThemeId } from '../theme/themeRegistry.ts';

export interface AppearanceSettings {
  themeId: string;
  /** Base UI font size in px (chrome/labels, not the editor). */
  appFontSize: number;
  /** The face the interface reads in — an id from fontRegistry.ts. */
  uiFontId: string;
  /** The face code is shown in outside the editor and terminal — same registry. */
  monoFontId: string;
}

export interface EditorSettings {
  /** A code-face id from fontRegistry.ts. */
  fontFamily: string;
  fontSize: number;
  /** Absolute line height in px. */
  lineHeight: number;
  fontLigatures: boolean;
}

export interface TerminalSettings {
  fontFamily: string;
  fontSize: number;
  /** Unitless line-height multiplier. */
  lineHeight: number;
  cursorBlink: boolean;
}

export interface GeneralSettings {
  terminalApp: string;
}

export type ProblemsLocation = 'bottom' | 'hidden';

export const PROBLEMS_LOCATIONS: readonly ProblemsLocation[] = ['bottom', 'hidden'];

export const PROBLEMS_LOCATION_LABELS: Record<ProblemsLocation, string> = {
  bottom: 'In the strip along the bottom',
  hidden: 'Do not show it'
};

export interface PanelsSettings {
  problemsLocation: ProblemsLocation;
}

export interface IntelligenceSettings {
  languageServers: boolean;
  languageServerEnabled: {
    csharp: boolean;
    typescript: boolean;
    rust: boolean;
  };
}

export interface AgentConfigChoice {
  model: string | null;
  reasoningEffort: string | null;
  approvalPolicy: string | null;
}

export interface AgentsSettings {
  lastChoiceByProvider: Record<string, AgentConfigChoice>;
}

export interface Settings {
  appearance: AppearanceSettings;
  editor: EditorSettings;
  terminal: TerminalSettings;
  general: GeneralSettings;
  panels: PanelsSettings;
  intelligence: IntelligenceSettings;
  agents: AgentsSettings;
}

export type SettingsSection = keyof Settings;

export const SETTINGS_SETTING_KEY = 'workbench.settings';

export function defaultSettings(): Settings {
  return {
    appearance: {
      themeId: DEFAULT_THEME_ID,
      appFontSize: 13,
      uiFontId: 'system',
      monoFontId: 'system'
    },
    editor: {
      fontFamily: DEFAULT_MONO_FONT_ID,
      fontSize: 13,
      lineHeight: 21,
      fontLigatures: false
    },
    terminal: {
      fontFamily: 'JetBrains Mono',
      fontSize: 15,
      lineHeight: 1.2,
      cursorBlink: true
    },
    general: {
      terminalApp: 'Warp'
    },
    panels: {
      problemsLocation: 'hidden'
    },
    intelligence: {
      languageServers: true,
      languageServerEnabled: { csharp: true, typescript: true, rust: true }
    },
    agents: {
      lastChoiceByProvider: {}
    }
  };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/**
 * Merge an untrusted persisted payload onto defaults, keeping only known keys
 * with matching types and valid enum/theme/font values.
 */
export function mergeWithDefaults(raw: unknown, fallbackThemeId?: unknown): Settings {
  const base = defaultSettings();
  if (isThemeId(fallbackThemeId)) {
    base.appearance.themeId = fallbackThemeId as string;
  }
  if (!isRecord(raw)) return base;

  for (const section of Object.keys(base) as SettingsSection[]) {
    const incoming = raw[section];
    if (!isRecord(incoming)) continue;
    const target = base[section] as unknown as Record<string, unknown>;
    for (const key of Object.keys(target)) {
      if (section === 'intelligence' && key === 'languageServerEnabled') continue;
      if (section === 'agents' && key === 'lastChoiceByProvider') continue;
      const next = incoming[key];
      if (next !== undefined && typeof next === typeof target[key]) {
        target[key] = next;
      }
    }
  }

  const intelligence = isRecord(raw.intelligence) ? raw.intelligence : {};
  const storedServers = isRecord(intelligence.languageServerEnabled)
    ? intelligence.languageServerEnabled
    : {};
  for (const id of ['csharp', 'typescript', 'rust'] as const) {
    if (typeof storedServers[id] === 'boolean') {
      base.intelligence.languageServerEnabled[id] = storedServers[id];
    }
  }

  const agents = isRecord(raw.agents) ? raw.agents : {};
  if (isRecord(agents.lastChoiceByProvider)) {
    for (const [provider, rawChoice] of Object.entries(agents.lastChoiceByProvider)) {
      if (!isRecord(rawChoice)) continue;
      base.agents.lastChoiceByProvider[provider] = {
        model: typeof rawChoice.model === 'string' ? rawChoice.model : null,
        reasoningEffort: typeof rawChoice.reasoningEffort === 'string' ? rawChoice.reasoningEffort : null,
        approvalPolicy: typeof rawChoice.approvalPolicy === 'string' ? rawChoice.approvalPolicy : null
      };
    }
  }

  if (!PROBLEMS_LOCATIONS.includes(base.panels.problemsLocation)) {
    base.panels.problemsLocation = 'hidden';
  }
  if (!isThemeId(base.appearance.themeId)) {
    base.appearance.themeId = isThemeId(fallbackThemeId) ? (fallbackThemeId as string) : DEFAULT_THEME_ID;
  }
  if (typeof base.editor.fontFamily !== 'string' || !base.editor.fontFamily.trim()) {
    base.editor.fontFamily = DEFAULT_MONO_FONT_ID;
  }
  if (typeof base.terminal.fontFamily !== 'string' || !base.terminal.fontFamily.trim()) {
    base.terminal.fontFamily = 'JetBrains Mono';
  }

  return base;
}

export type SettingsPersistWriter = (
  value: Settings,
  options: { signal: AbortSignal }
) => Promise<void>;

/**
 * Coordinates hydration vs local mutation races and cancels superseded saves.
 * Owned by `appSettingsStore` and tested directly for concurrency/cancellation edge cases.
 */
export class SettingsPersistenceCoordinator {
  #hydrated = false;
  #mutatedBeforeHydration = false;
  #lastPersistedJson: string | null = null;
  #saveScope: AbortScope = createAbortScope();
  #disposed = false;
  #writer: SettingsPersistWriter;

  constructor(writer: SettingsPersistWriter) {
    this.#writer = writer;
  }

  get hydrated(): boolean {
    return this.#hydrated;
  }

  noteLocalMutation(): void {
    if (!this.#hydrated) {
      this.#mutatedBeforeHydration = true;
    }
  }

  /**
   * Reconciles a snapshot received from the backend `preferences` topic.
   * Returns merged `Settings` when local state should adopt it, or `null` when
   * local changes take precedence (or the payload matches what we already persisted).
   */
  reconcileRemote(
    raw: unknown,
    fallbackThemeId: unknown,
    currentSnapshot: Settings
  ): { apply: Settings | null; flushLocal: boolean } {
    const merged = mergeWithDefaults(raw, fallbackThemeId);
    const mergedJson = JSON.stringify(merged);
    const currentJson = JSON.stringify(currentSnapshot);

    if (!this.#hydrated) {
      this.#hydrated = true;
      if (this.#mutatedBeforeHydration) {
        this.#lastPersistedJson = null;
        return { apply: null, flushLocal: true };
      }
      this.#lastPersistedJson = mergedJson;
      return {
        apply: mergedJson === currentJson ? null : merged,
        flushLocal: false
      };
    }

    if (mergedJson === this.#lastPersistedJson || mergedJson === currentJson) {
      this.#lastPersistedJson = mergedJson;
      return { apply: null, flushLocal: false };
    }
    this.#lastPersistedJson = mergedJson;
    return { apply: merged, flushLocal: false };
  }

  /**
   * Persists the latest settings snapshot, cancelling any superseded in-flight write.
   * Returns `{ saved: boolean; error: string | null }`.
   */
  async persist(snapshot: Settings): Promise<{ saved: boolean; error: string | null }> {
    if (this.#disposed || !this.#hydrated) return { saved: false, error: null };
    const serialized = JSON.stringify(snapshot);
    if (serialized === this.#lastPersistedJson) return { saved: false, error: null };

    const signal = this.#saveScope.next();
    this.#lastPersistedJson = serialized;
    try {
      await this.#writer(snapshot, { signal });
      if (signal.aborted || this.#disposed) return { saved: false, error: null };
      return { saved: true, error: null };
    } catch (error) {
      if (signal.aborted || this.#disposed) return { saved: false, error: null };
      if (this.#lastPersistedJson === serialized) {
        this.#lastPersistedJson = null;
      }
      return {
        saved: false,
        error: error instanceof Error ? error.message : String(error)
      };
    }
  }

  dispose(): void {
    this.#disposed = true;
    this.#saveScope.dispose();
  }
}

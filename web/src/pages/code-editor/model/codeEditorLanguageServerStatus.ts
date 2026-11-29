/**
 * Language server status chip labels and ready-gate coordination.
 * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/editor/languageServerStatus.ts`.
 */

export type LanguageServerState = 'not-running' | 'starting' | 'indexing' | 'ready' | 'disabled';

const KNOWN_STATES: readonly string[] = [
  'not-running',
  'starting',
  'indexing',
  'ready',
  'disabled'
];

export interface LanguageServerChip {
  label: string;
  tooltip: string;
  tone: 'ready' | 'working' | 'off';
}

export interface LanguageServerStatusMessage {
  root: string;
  language: string;
  state: LanguageServerState;
  detail: string | null;
}

function fieldOf(status: unknown, name: string): unknown {
  if (!status || typeof status !== 'object') return undefined;
  return (status as Record<string, unknown>)[name];
}

export function readLanguageServerState(status: unknown): LanguageServerState | null {
  const state = fieldOf(status, 'state');
  if (typeof state !== 'string' || !KNOWN_STATES.includes(state)) return null;
  return state as LanguageServerState;
}

export function readLanguageServerDetail(status: unknown): string | null {
  const detail = fieldOf(status, 'detail');
  if (typeof detail !== 'string') return null;
  const trimmed = detail.trim();
  return trimmed.length > 0 ? trimmed : null;
}

const LANGUAGE_NAMES: Record<string, string> = {
  csharp: 'C#',
  typescript: 'TypeScript',
  typescriptreact: 'TypeScript',
  javascript: 'JavaScript',
  javascriptreact: 'JavaScript',
  rust: 'Rust',
  svelte: 'Svelte',
  python: 'Python',
  go: 'Go',
  json: 'JSON',
  sql: 'SQL',
  html: 'HTML',
  css: 'CSS',
  yaml: 'YAML',
  markdown: 'Markdown'
};

export function languageDisplayName(language: string): string {
  const key = language.trim().toLowerCase();
  if (!key) return 'This file';
  return LANGUAGE_NAMES[key] ?? key.charAt(0).toUpperCase() + key.slice(1);
}

const SHORT_LANGUAGE_LABELS: Record<string, string> = {
  csharp: 'C#',
  typescript: 'TS',
  typescriptreact: 'TS',
  javascript: 'JS',
  javascriptreact: 'JS',
  rust: 'RS',
  svelte: 'SV',
  python: 'PY',
  go: 'GO',
  json: 'JSN',
  sql: 'SQL',
  html: 'HT',
  css: 'CSS',
  yaml: 'YML',
  markdown: 'MD'
};

export const NO_LANGUAGE_LABEL = '—';

export function languageShortLabel(language: string | null): string {
  const key = language?.trim().toLowerCase() ?? '';
  if (!key) return NO_LANGUAGE_LABEL;
  return SHORT_LANGUAGE_LABELS[key] ?? key.slice(0, 2).toUpperCase();
}

export function describeLanguageServer(
  language: string,
  status: unknown
): LanguageServerChip | null {
  const state = readLanguageServerState(status);
  if (!state) return null;

  const name = languageDisplayName(language);
  const detail = readLanguageServerDetail(status);

  const wording: Record<
    LanguageServerState,
    { label: string; standby: string; tone: LanguageServerChip['tone'] }
  > = {
    ready: { label: `${name}: ready`, standby: `The ${name} language server is ready.`, tone: 'ready' },
    indexing: {
      label: `${name}: indexing…`,
      standby: `The ${name} language server is reading the project.`,
      tone: 'working'
    },
    starting: {
      label: `${name}: starting…`,
      standby: `The ${name} language server is starting up.`,
      tone: 'working'
    },
    'not-running': {
      label: `${name}: not running`,
      standby: `No ${name} language server is running for this project yet.`,
      tone: 'off'
    },
    disabled: {
      label: `${name} server is off`,
      standby: `The ${name} language server is switched off in Settings.`,
      tone: 'off'
    }
  };

  const { label, standby, tone } = wording[state];
  return { label, tooltip: detail ?? standby, tone };
}

export function languageServerLanguageFor(language: string): string {
  if (language === 'tsx') return 'typescript';
  if (language === 'jsx') return 'javascript';
  return language;
}

export function statusMessageIsAboutThisFile(
  message: unknown,
  projectRoot: string | null,
  language: string | null
): boolean {
  if (!projectRoot || !language) return false;
  const messageRoot = fieldOf(message, 'root');
  const messageLanguage = fieldOf(message, 'language');
  if (typeof messageRoot !== 'string' || typeof messageLanguage !== 'string') return false;
  return (
    messageRoot === projectRoot &&
    languageServerLanguageFor(messageLanguage) === languageServerLanguageFor(language)
  );
}

export function languageServerIsBusy(state: LanguageServerState | null): boolean {
  return state === 'starting' || state === 'indexing';
}

export interface LanguageServerGate {
  readonly state: LanguageServerState | null;
  setState(next: LanguageServerState | null): void;
  isBusy(): boolean;
  onReady(callback: () => void): () => void;
  releaseAll(): void;
}

export function createLanguageServerGate(): LanguageServerGate {
  let state: LanguageServerState | null = null;
  let waiting: Array<() => void> = [];

  function letEveryoneThrough(): void {
    const released = waiting;
    waiting = [];
    for (const resume of released) resume();
  }

  return {
    get state() {
      return state;
    },
    setState(next: LanguageServerState | null): void {
      state = next;
      if (!languageServerIsBusy(state)) letEveryoneThrough();
    },
    isBusy(): boolean {
      return languageServerIsBusy(state);
    },
    onReady(callback: () => void): () => void {
      if (!languageServerIsBusy(state)) {
        callback();
        return () => {};
      }
      let active = true;
      const release = () => {
        if (!active) return;
        active = false;
        callback();
      };
      waiting.push(release);
      return () => {
        if (!active) return;
        active = false;
        waiting = waiting.filter((candidate) => candidate !== release);
      };
    },
    releaseAll(): void {
      letEveryoneThrough();
    }
  };
}

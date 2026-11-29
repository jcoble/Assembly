/** Ghostty Web renderer seam for the workspace terminal. */
import type { ITheme, Terminal } from 'ghostty-web';
import { terminalThemeForMode, type ThemeMode } from '@/shared/theme';

export interface TerminalView {
  write(data: string | Uint8Array): void;
  fit(): void;
  resize?(cols: number, rows: number): void;
  focus(): void;
  setVisible(visible: boolean): void;
  dispose(): void;
}

export type GhosttyModules = Awaited<ReturnType<typeof loadGhosttyModules>>;

export interface TerminalViewHooks {
  onData(data: string): void;
  onResize(cols: number, rows: number): void;
}

const DEFAULT_TERMINAL_FONT_FAMILY =
  '"JetBrains Mono", ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace';
const DEFAULT_TERMINAL_FONT_SIZE = 13.5;

const liveTerminals = new Map<Terminal, () => void>();

export function applyTerminalTheme(mode: ThemeMode): void {
  const palette: ITheme = { ...terminalThemeForMode(mode) };
  for (const terminal of liveTerminals.keys()) {
    terminal.renderer?.setTheme(palette);
  }
}

export async function loadGhosttyModules(): Promise<typeof import('ghostty-web')> {
  const modules = await import('ghostty-web');
  await modules.init();
  return modules;
}

export function makeTerminalView(
  modules: GhosttyModules,
  host: HTMLElement,
  hooks: TerminalViewHooks,
  themeMode: ThemeMode = 'glass'
): TerminalView {
  const terminal = new modules.Terminal({
    convertEol: true,
    // Keep cursor steady so idle terminals never spin an internal blink interval.
    cursorBlink: false,
    cursorStyle: 'block',
    fontFamily: DEFAULT_TERMINAL_FONT_FAMILY,
    fontSize: DEFAULT_TERMINAL_FONT_SIZE,
    scrollback: 8000,
    theme: { ...terminalThemeForMode(themeMode) }
  });
  const fitAddon = new modules.FitAddon();
  terminal.loadAddon(fitAddon);
  terminal.open(host);

  let disposed = false;

  function fit(): void {
    if (disposed) return;
    try {
      fitAddon.fit();
    } catch {
      // Hidden or zero-sized host: keep the last known geometry.
    }
    hooks.onResize(terminal.cols, terminal.rows);
  }

  liveTerminals.set(terminal, fit);
  const inputDisposable = terminal.onData((data) => hooks.onData(data));

  function handleFontsLoaded(): void {
    fit();
  }

  document.fonts?.addEventListener('loadingdone', handleFontsLoaded);

  return {
    write(data: string | Uint8Array): void {
      if (disposed) return;
      terminal.write(data);
    },

    fit,

    resize(cols: number, rows: number): void {
      if (disposed || !Number.isFinite(cols) || !Number.isFinite(rows)) return;
      if (cols < 1 || rows < 1) return;
      terminal.resize(Math.trunc(cols), Math.trunc(rows));
    },

    focus(): void {
      if (disposed) return;
      terminal.focus();
    },

    setVisible(visible: boolean): void {
      if (disposed) return;
      host.style.display = visible ? 'block' : 'none';
      if (visible) fit();
    },

    dispose(): void {
      if (disposed) return;
      disposed = true;
      document.fonts?.removeEventListener('loadingdone', handleFontsLoaded);
      liveTerminals.delete(terminal);
      inputDisposable.dispose();
      fitAddon.dispose();
      terminal.dispose();
    }
  };
}

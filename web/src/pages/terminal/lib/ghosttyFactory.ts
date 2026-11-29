/** Ghostty Web renderer seam for the workspace terminal. */
import type { ITheme, Terminal } from 'ghostty-web';
import ghosttyWasmUrl from 'ghostty-web/ghostty-vt.wasm?url';
import { terminalThemeForMode, type ThemeMode } from '@/shared/theme';
import { TERMINAL_BACKTAB_SEQ, isTerminalBacktabKey } from './terminalBacktabKey';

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
const wasmLogDecoder = new TextDecoder();
let compiledWasmModulePromise: Promise<WebAssembly.Module> | null = null;

async function compileGhosttyWasmModule(): Promise<WebAssembly.Module> {
  const response = await fetch(ghosttyWasmUrl);
  if (!response.ok) {
    throw new Error(`Failed to fetch Ghostty WASM: ${response.status} ${response.statusText}`);
  }
  const bytes = await response.arrayBuffer();
  if (bytes.byteLength === 0) {
    throw new Error('Ghostty WASM asset is empty (0 bytes).');
  }
  return await WebAssembly.compile(bytes);
}

async function getCompiledGhosttyWasmModule(): Promise<WebAssembly.Module> {
  const inFlight = compiledWasmModulePromise ?? compileGhosttyWasmModule();
  compiledWasmModulePromise = inFlight;
  try {
    return await inFlight;
  } catch (cause) {
    if (compiledWasmModulePromise === inFlight) {
      compiledWasmModulePromise = null;
    }
    throw cause;
  }
}

export function applyTerminalTheme(mode: ThemeMode): void {
  const palette: ITheme = { ...terminalThemeForMode(mode) };
  for (const terminal of liveTerminals.keys()) {
    terminal.renderer?.setTheme(palette);
    if (terminal.wasmTerm) {
      terminal.renderer?.render(terminal.wasmTerm, true, terminal.viewportY, terminal);
    }
  }
}

export async function loadGhosttyModules(): Promise<{
  Terminal: typeof import('ghostty-web').Terminal;
  FitAddon: typeof import('ghostty-web').FitAddon;
  ghostty: import('ghostty-web').Ghostty;
}> {
  const [modules, wasmModule] = await Promise.all([
    import('ghostty-web'),
    getCompiledGhosttyWasmModule()
  ]);
  // Instantiate a fresh zeroed WebAssembly.Memory from the cached compiled module
  // per mounted terminal. ghostty-web@0.4.0's shared init() heap does not zero
  // freed pages on wasmTerm.free(), while caching the compiled WebAssembly.Module
  // avoids re-decoding and re-JITing the 564 KB WASM blob on every terminal swap.
  let instance: WebAssembly.Instance | null = null;
  const instantiated = await WebAssembly.instantiate(wasmModule, {
    env: {
      log: (ptr: number, len: number): void => {
        const memory = instance?.exports.memory;
        if (!(memory instanceof WebAssembly.Memory)) return;
        const bytes = new Uint8Array(memory.buffer, ptr, len);
        console.log('[ghostty-vt]', wasmLogDecoder.decode(bytes));
      }
    }
  });
  instance = instantiated;
  const ghostty = new modules.Ghostty(instantiated);
  return {
    Terminal: modules.Terminal,
    FitAddon: modules.FitAddon,
    ghostty
  };
}

export function makeTerminalView(
  modules: GhosttyModules,
  host: HTMLElement,
  hooks: TerminalViewHooks,
  themeMode: ThemeMode = 'glass'
): TerminalView {
  const terminal = new modules.Terminal({
    ghostty: modules.ghostty,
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

  // ghostty-web@0.4.0 maps both Tab and Shift+Tab to plain "\t".
  // Intercept plain Shift+Tab (including Linux WebKitGTK ISO_Left_Tab where key is
  // "Unidentified" with code "Tab") and send standard backtab CSI Z (\x1b[Z]) to match GPUI.
  // Returning true tells ghostty-web to preventDefault() and skip its default handler.
  terminal.attachCustomKeyEventHandler((event) => {
    if (isTerminalBacktabKey(event)) {
      if (!disposed) hooks.onData(TERMINAL_BACKTAB_SEQ);
      return true;
    }
    return false;
  });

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

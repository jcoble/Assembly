/**
 * fontApplier.ts — applies interface & code font tokens (`--font-ui`, `--font-mono`,
 * `--app-font-size`) live onto the document root so the whole app follows Settings.
 */

import { getMonoFont, getUiFont, type ShellFont } from './fontRegistry.ts';

const UI_TOKEN = '--font-ui';
const MONO_TOKEN = '--font-mono';
const SIZE_TOKEN = '--app-font-size';

function paintTargets(root?: HTMLElement | null): HTMLElement[] {
  if (typeof document === 'undefined') return [];
  const targets: HTMLElement[] = [document.documentElement];
  const shell = root ?? document.querySelector<HTMLElement>('.next-shell');
  if (shell && shell !== document.documentElement) targets.push(shell);
  return targets;
}

/** Apply reading face `id` to `--font-ui` across the document. */
export function applyUiFont(id: unknown, options: { root?: HTMLElement | null } = {}): ShellFont {
  const font = getUiFont(id);
  for (const target of paintTargets(options.root)) {
    target.style.setProperty(UI_TOKEN, font.stack);
  }
  return font;
}

/** Apply code face `id` to `--font-mono` across the document. */
export function applyMonoFont(id: unknown, options: { root?: HTMLElement | null } = {}): ShellFont {
  const font = getMonoFont(id);
  for (const target of paintTargets(options.root)) {
    target.style.setProperty(MONO_TOKEN, font.stack);
  }
  return font;
}

/** Apply base interface font size (clamped to 11..18px) to `--app-font-size`. */
export function applyAppFontSize(sizePx: number, options: { root?: HTMLElement | null } = {}): number {
  const clamped = Number.isFinite(sizePx) ? Math.min(18, Math.max(11, Math.round(sizePx))) : 13;
  for (const target of paintTargets(options.root)) {
    target.style.setProperty(SIZE_TOKEN, `${clamped}px`);
  }
  return clamped;
}

/** Apply stored UI font, mono font, and optional interface font size together. */
export function applyStoredFonts(
  appearance: { uiFontId: string; monoFontId: string; appFontSize?: number },
  root?: HTMLElement | null
): void {
  applyUiFont(appearance.uiFontId, { root });
  applyMonoFont(appearance.monoFontId, { root });
  if (appearance.appFontSize !== undefined) {
    applyAppFontSize(appearance.appFontSize, { root });
  }
}

/** Remove inline font overrides from the document root. */
export function clearFonts(root?: HTMLElement | null): void {
  for (const target of paintTargets(root)) {
    target.style.removeProperty(UI_TOKEN);
    target.style.removeProperty(MONO_TOKEN);
    target.style.removeProperty(SIZE_TOKEN);
  }
}

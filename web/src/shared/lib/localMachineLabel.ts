/**
 * OS-aware label for the local machine (`This Mac` on macOS, `This computer` on Linux/Windows).
 * Seeded from the user-agent/platform at startup and updated declaratively from
 * `providers/catalog`'s `localMachineLabel` field so pure `.ts` modules and tests share one source.
 */

let backendLocalLabel: string | null = null;

export function detectDefaultLocalMachineLabel(platformHint?: string | null): string {
  const hint = (
    platformHint ??
    (typeof navigator !== 'undefined'
      ? `${navigator.platform ?? ''} ${navigator.userAgent ?? ''}`
      : '')
  ).toLowerCase();
  if (hint.includes('mac') || hint.includes('darwin')) return 'This Mac';
  if (hint.includes('linux') || hint.includes('win')) return 'This computer';
  return 'This computer';
}

export function getLocalMachineLabel(): string {
  return backendLocalLabel || detectDefaultLocalMachineLabel();
}

export function setLocalMachineLabel(label: string | null | undefined): void {
  const trimmed = typeof label === 'string' ? label.trim() : '';
  backendLocalLabel = trimmed.length > 0 ? trimmed : null;
}

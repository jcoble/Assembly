/**
 * Detects plain `Shift+Tab` keyboard events for terminal backtab (`\x1b[Z`).
 *
 * On Linux X11 (`ISO_Left_Tab`), WebKitGTK delivers `Shift+Tab` with
 * `key: 'Unidentified'` and `code: 'Tab'`, so both `key` and `code` are checked.
 */

export const TERMINAL_BACKTAB_SEQ = '\x1b[Z';

export interface TerminalKeyEventLike {
  type: string;
  key: string;
  code: string;
  shiftKey: boolean;
  ctrlKey: boolean;
  metaKey: boolean;
  altKey: boolean;
}

export function isTerminalBacktabKey(event: TerminalKeyEventLike): boolean {
  return (
    event.type === 'keydown' &&
    (event.key === 'Tab' || event.code === 'Tab') &&
    event.shiftKey &&
    !event.ctrlKey &&
    !event.metaKey &&
    !event.altKey
  );
}

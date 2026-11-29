import assert from 'node:assert/strict';
import test from 'node:test';
import {
  TERMINAL_BACKTAB_SEQ,
  isTerminalBacktabKey,
  type TerminalKeyEventLike
} from './terminalBacktabKey.ts';

function makeKeyEvent(overrides: Partial<TerminalKeyEventLike>): TerminalKeyEventLike {
  return {
    type: 'keydown',
    key: 'Tab',
    code: 'Tab',
    shiftKey: false,
    ctrlKey: false,
    metaKey: false,
    altKey: false,
    ...overrides
  };
}

test('isTerminalBacktabKey matches Shift+Tab on macOS/Chrome and Linux WebKitGTK ISO_Left_Tab', () => {
  assert.equal(TERMINAL_BACKTAB_SEQ, '\x1b[Z');
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ key: 'Tab', code: 'Tab', shiftKey: true })),
    true
  );
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ key: 'Unidentified', code: 'Tab', shiftKey: true })),
    true
  );
});

test('isTerminalBacktabKey rejects plain Tab, extra modifiers, and non-keydown events', () => {
  assert.equal(isTerminalBacktabKey(makeKeyEvent({ shiftKey: false })), false);
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ shiftKey: true, ctrlKey: true })),
    false
  );
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ shiftKey: true, altKey: true })),
    false
  );
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ shiftKey: true, metaKey: true })),
    false
  );
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ type: 'keyup', shiftKey: true })),
    false
  );
  assert.equal(
    isTerminalBacktabKey(makeKeyEvent({ key: 'Enter', code: 'Enter', shiftKey: true })),
    false
  );
});
